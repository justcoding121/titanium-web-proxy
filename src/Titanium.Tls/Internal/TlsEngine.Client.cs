using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

internal sealed partial class TlsEngine
{
    private const ushort CipherAes128GcmSha256 = 0x1301;
    private const byte AlertUnexpectedMessage = 10;
    private const byte AlertIllegalParameter = 47;
    private const byte AlertDecryptError = 51;
    private const byte AlertMissingExtension = 109;
    private const int MaxTicketsStored = 8;
    private const int MaxStoredTicketBytes = 2048;

    /// <summary>
    /// The <c>psk_key_exchange_modes</c> body this client offers: one mode, <c>psk_dhe_ke</c> (1). The
    /// extension keeps the forward secret key exchange in a resumed handshake, which is what a server needs
    /// before it will accept a ticket.
    /// </summary>
    private static ReadOnlySpan<byte> PskDheKeyExchangeModes => [0x01, 0x01];

    /// <summary>
    /// Test switch. Overrides the <c>psk_key_exchange_modes</c> body this client offers, so a case can model a
    /// peer that offers only <c>psk_ke</c> or that offers no mode list at all. An empty array omits the
    /// extension; null keeps <see cref="PskDheKeyExchangeModes"/>.
    /// </summary>
    internal byte[]? PskModesOffer { get; set; }

    /// <summary>The modes body this hello writes, honoring <see cref="PskModesOffer"/>.</summary>
    private ReadOnlySpan<byte> OfferedPskModes => PskModesOffer is null ? PskDheKeyExchangeModes : PskModesOffer;

    // RFC 9849 section 5: both the ECHHelloRetryRequest confirmation and the random value a server
    // sends when it did not decrypt the outer hello are exactly eight bytes.
    private const int EchHelloRetryConfirmationLength = 8;

    private static readonly byte[] EmptyCertificate = [11, 0, 0, 4, 0, 0, 0, 0];
    private static readonly byte[] EndOfEarlyDataMessage = [5, 0, 0, 0];
    private const string ProfileName = "tls";

    private static ReadOnlySpan<byte> DowngradeTls12 => [0x44, 0x4F, 0x57, 0x4E, 0x47, 0x52, 0x44, 0x01];
    private static ReadOnlySpan<byte> DowngradeTls11 => [0x44, 0x4F, 0x57, 0x4E, 0x47, 0x52, 0x44, 0x00];

    private readonly ushort[] _offered = new ushort[32];
    private int _offeredCount;
    private byte[]? _profileRetry;
    private IPrivateKeyShare? _extraShare;
    private ushort _extraGroup;
    private bool _certificateAllowsP256;
    private bool _certificateAllowsRsaPss;
    private bool _replyApplicationSettings;
    private IPrivateKeyShare? _share;
    private readonly byte[] _clientRandom = new byte[32];
    private readonly byte[] _legacySessionId = new byte[32];
    private TlsRecordProtector? _read;
    private TlsRecordProtector? _write;
    private SecretBuffer? _clientHandshakeSecret;
    private SecretBuffer? _serverHandshakeSecret;
    private SecretBuffer? _resumptionMaster;
    private PooledBufferWriter? _flightWriter;
    private PooledBufferWriter? _joinWriter;

    internal X509Certificate2Collection? TrustAnchors { get; set; }

    internal X509RevocationMode RevocationMode { get; set; } = X509RevocationMode.NoCheck;

    internal X509Certificate2? LocalCertificate { get; set; }

    internal Func<string[]?, X509Certificate2?>? ChooseLocalCertificate { get; set; }

    private string[]? _acceptableIssuers;

    internal string[]? ApplicationProtocols { get; set; }

    internal TlsFingerprintProfile? FingerprintProfile { get; set; }

    internal bool OfferStatusRequest { get; set; }

    /// <summary>Offers the ALPS application-settings extension. A server that accepts it is answered before Finished.</summary>
    internal bool OfferApplicationSettings { get; set; }

    internal SslPolicyErrors ServerCertificateErrors { get; private set; }

    internal byte[]? StapledOcspResponse { get; private set; }

    internal byte[]? SignedCertificateTimestamps { get; private set; }
    private byte[]? _cookie;
    private byte[]? _psk;
    private byte[]? _ticketIdentity;

    /// <summary>
    /// The RFC 8879 algorithms this client's ClientHello offered. Empty when it did not offer
    /// <c>compress_certificate</c>, which makes a <c>CompressedCertificate</c> unsolicited.
    /// The vector length is one byte, so 128 entries hold any list that vector can carry.
    /// </summary>
    private readonly ushort[] _compressionAlgorithms = new ushort[128];
    private int _compressionAlgorithmCount;
    private int _ticketsStored;
    private uint _ticketAgeAdd;
    private long _ticketIssued;
    private ushort _shareGroup = (ushort)NamedGroup.X25519;
    private ushort _generatedGroup;
    private int _publicLength = 32;
    private ushort _selectedCipher;
    private ushort[] _offeredCiphers = [0x1301];
    private HashAlgorithmName _hash = HashAlgorithmName.SHA256;
    private TlsAeadSuite _aead = TlsAeadSuite.Aes128Gcm;
    private int _keyLength = 16;
    private bool _hrrSeen;
    private bool _certificateRequested;
    private bool _pskSelected;
    private bool _randomReady;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseFlightWriters();
        _share?.Dispose();
        _extraShare?.Dispose();
        _read?.Dispose();
        _write?.Dispose();
        _earlyRead?.Dispose();
        _earlyWrite?.Dispose();
        _earlyTraffic?.Dispose();
        _clientHandshakeSecret?.Dispose();
        _serverHandshakeSecret?.Dispose();
        _clientApplication?.Dispose();
        _serverApplication?.Dispose();
        _exporter?.Dispose();
        _serverCheck?.Dispose();
        _remoteCertificate?.Dispose();
        if (_plaintext is not null)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(_plaintext, clearArray: true);
            _plaintext = null;
        }

        ReturnHandshakeBuffers();
        _resumptionMaster?.Dispose();
        _transcript?.Dispose();
        _schedule?.Dispose();
        ReleaseTls12Material();
        if (_psk is not null)
        {
            CryptographicOperations.ZeroMemory(_psk);
        }
    }

    private void WriteClientHello(TlsOutput output)
    {
        if (!PrepareClientHello(output))
        {
            return;
        }

        if (FingerprintProfile is not null)
        {
            WriteProfileHello(output);
            return;
        }

        byte[]? hello = OffersTls12 ? BuildClientHelloOfferingTls12() : BuildClientHello();
        hello = ResolveHello(hello, output);
        if (hello is null)
        {
            return;
        }

        EmitClientHello(output, hello);
    }

    private bool PrepareClientHello(TlsOutput output)
    {
        if (!OffersTls13 && !OffersTls12)
        {
            Fail(output, AlertProtocolVersion);
            return false;
        }

        if (_schedule!.Stage == KeyScheduleStage.None)
        {
            // A ticket is loaded whenever TLS 1.3 is on the table, including the dual-stack hello the handler
            // sends by default: a client that never loads its ticket can never resume. A TLS 1.2-only hello
            // stays on the TLS 1.2 key schedule, which no ticket feeds.
            if (OffersTls13)
            {
                LoadTicket();
            }

            _schedule.InitializeEarly(_psk ?? ReadOnlySpan<byte>.Empty);
        }

        if (!_randomReady)
        {
            _entropy.Fill(_clientRandom);
            if (!DatagramTransport)
            {
                _entropy.Fill(_legacySessionId);
            }

            _randomReady = true;
        }

        EnsureShare();
        return true;
    }

    private byte[]? ResolveHello(byte[]? hello, TlsOutput output)
    {
        if (hello is null && _psk is not null)
        {
            CryptographicOperations.ZeroMemory(_psk);
            _psk = null;
            _ticketIdentity = null;
            _cache?.Forget(_serverName ?? string.Empty, ProfileName);
            hello = BuildClientHello();
        }

        if (hello is null)
        {
            Fail(output, AlertInternalError);
            return null;
        }

        // The binder covers the hello up to the binder itself. A dual-stack hello carries the same
        // pre_shared_key a TLS 1.3-selecting server may accept, but a hello with no PSK extension carries
        // nothing to patch, so writing there would overwrite the last extension's bytes.
        if (_psk is not null && OffersTls13 && !OfferedPskModes.IsEmpty)
        {
            PatchBinder(hello);
        }
        else
        {
            _transcript!.Append(hello);
        }

        if (!OffersTls12)
        {
            _offeredCiphers = [CipherAes128GcmSha256];
        }

        return hello;
    }

    private void EmitClientHello(TlsOutput output, byte[] hello)
    {
        _offeringEarly = !OffersTls12 && OfferingEarlyData();
        if (_offeringEarly)
        {
            InstallClientEarlyKeys();
            int budget = SendOversizedEarlyData
                ? _earlyPlaintext!.Length
                : (int)Math.Min(_earlyPlaintext!.Length, _ticketMaxEarlyData);
            _earlySent = budget;
            EarlyDataLacksForwardSecrecy = true;
        }
        else if (_earlyPlaintext is { Length: > 0 })
        {
            _replayEarlyAtApplication = true;
        }

        if (DatagramTransport)
        {
            output.AddDatagram(0, hello);
        }
        else
        {
            WritePlaintextHandshake(output, hello);
            if (_offeringEarly)
            {
                WriteEarlyRecords(output, _earlyPlaintext.AsSpan(0, _earlySent));
            }
        }
    }

    private void HandleClient(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (_tls12Handshake && type != HandshakeType.ServerHello)
        {
            HandleTls12Client(type, bodyLength, output);
            return;
        }

        if (type == HandshakeType.ServerHello)
        {
            OnServerHello(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.EncryptedExtensions)
        {
            OnEncryptedExtensions(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.CertificateRequest)
        {
            OnCertificateRequest(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.Certificate)
        {
            OnCertificate(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.CompressedCertificate)
        {
            OnCompressedCertificate(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.CertificateVerify)
        {
            OnCertificateVerify(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.Finished)
        {
            OnFinished(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.NewSessionTicket)
        {
            OnTicket(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.KeyUpdate)
        {
            OnKeyUpdate(bodyLength, output);
        }
    }

    private void OnServerHello(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.ServerHello, bodyLength);
        if (TryTakeTls12ServerHello(message, output))
        {
            return;
        }

        if (!HandshakeMessages.TryReadServerHello(message, out ServerHelloView hello, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (!ServerHelloShapeOk(hello, output))
        {
            return;
        }

        if (hello.IsHelloRetryRequest)
        {
            OnHelloRetry(hello, message, output);
            return;
        }

        AcceptNegotiatedServerHello(hello, message, output);
    }

    private bool TryTakeTls12ServerHello(byte[] message, TlsOutput output)
    {
        if (OffersTls12
            && HandshakeMessages.TryReadServerHelloV12(message, out ServerHelloView legacyHello, out _)
            && !SelectedTls13(legacyHello))
        {
            OnServerHelloTls12(legacyHello, message, output);
            return true;
        }

        return false;
    }

    private bool ServerHelloShapeOk(ServerHelloView hello, TlsOutput output)
    {
        if (hello.LegacyVersion != 0x0303 || hello.CompressionMethod != 0)
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        if (!ResponseExtensionsAreOffered(hello.Extensions, hello.IsHelloRetryRequest, out byte extensionAlert))
        {
            Fail(output, extensionAlert);
            return false;
        }

        ReadOnlySpan<byte> expectedSession = DatagramTransport ? ReadOnlySpan<byte>.Empty : _legacySessionId;
        if (!hello.SessionId.SequenceEqual(expectedSession))
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        return true;
    }

    private void AcceptNegotiatedServerHello(ServerHelloView hello, byte[] message, TlsOutput output)
    {
        if (!TryServerVersion(hello, out byte versionAlert, out bool legacyServer))
        {
            if (legacyServer)
            {
                State = TlsEngineState.Closed;
                throw new TlsVersionNotSupportedException();
            }

            Fail(output, versionAlert);
            return;
        }

        _negotiatedVersion = 0x0304;
        if (!TlsAlgorithmSet.AllowsCipher(_algorithmPolicy, hello.CipherSuite)
            || !OfferedCipher(hello.CipherSuite)
            || !Suite(hello.CipherSuite, out HashAlgorithmName negotiatedHash, out TlsAeadSuite negotiatedAead, out int negotiatedKey)
            || (_hrrSeen && hello.CipherSuite != _selectedCipher))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (!TrySharedSecret(hello.Extensions, out byte[]? secret))
        {
            Fail(output, secret is null ? AlertMissingExtension : AlertIllegalParameter);
            return;
        }

        if (!TrySelectedPreSharedKey(hello.Extensions, out bool selectedPreSharedKey, out byte pskAlert))
        {
            CryptographicOperations.ZeroMemory(secret);
            Fail(output, pskAlert);
            return;
        }

        _pskSelected = selectedPreSharedKey;
        _resumed = selectedPreSharedKey;
        if (!selectedPreSharedKey && _psk is not null)
        {
            _schedule!.AbandonPreSharedKey();
            CryptographicOperations.ZeroMemory(_psk);
            _psk = null;
        }

        _hash = negotiatedHash;
        _aead = negotiatedAead;
        _keyLength = negotiatedKey;
        if (negotiatedHash != HashAlgorithmName.SHA256)
        {
            _transcript!.Retarget(negotiatedHash);
            _schedule!.Dispose();
            _schedule = new TlsKeySchedule(negotiatedHash);
            _schedule.InitializeEarly(_psk ?? ReadOnlySpan<byte>.Empty);
        }

        _selectedCipher = hello.CipherSuite;
        _transcript!.Append(message);
        Span<byte> hash = stackalloc byte[48];
        _transcript.CurrentHash(hash);
        _schedule!.AdvanceToHandshake(secret);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(secret);
        InstallHandshakeKeys(hash);
        State = TlsEngineState.WaitEncryptedExtensions;
        _endOfRecord = true;
    }

    private void InstallHandshakeKeys(ReadOnlySpan<byte> transcriptHash)
    {
        _clientHandshakeSecret?.Dispose();
        _serverHandshakeSecret?.Dispose();
        int hashLength = HashLength;
        _clientHandshakeSecret = new SecretBuffer(hashLength);
        _serverHandshakeSecret = new SecretBuffer(hashLength);
        _schedule!.HandshakeTrafficSecret(true, transcriptHash[..hashLength], _clientHandshakeSecret.Span);
        _schedule.HandshakeTrafficSecret(false, transcriptHash[..hashLength], _serverHandshakeSecret.Span);
        if (DatagramTransport)
        {
            _alertsEncrypted = true;
            return;
        }

        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        TlsKeySchedule.DeriveTrafficKeys(_hash, _serverHandshakeSecret.Span, key[.._keyLength], iv);
        _read?.Dispose();
        _read = new TlsRecordProtector(_aead, key[.._keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        TlsKeySchedule.DeriveTrafficKeys(_hash, _clientHandshakeSecret.Span, key[.._keyLength], iv);
        _write?.Dispose();
        _write = new TlsRecordProtector(_aead, key[.._keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        _alertsEncrypted = true;
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(key);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(iv);
    }

    private void OnHelloRetry(ServerHelloView hello, byte[] message, TlsOutput output)
    {
        if (_hrrSeen)
        {
            Fail(output, AlertUnexpectedMessage);
            return;
        }

        bool tls13 = TryServerVersion(hello, out byte versionAlert, out _);
        if (!tls13)
        {
            Fail(output, versionAlert == 0 ? AlertIllegalParameter : versionAlert);
            return;
        }

        // RFC 8446 section 4.1.4: the retry names the suite the server picked, and it must be one the hello offered.
        if (!HelloRetryCipherOk(hello, out HashAlgorithmName retryHash, output))
        {
            return;
        }

        bool hasGroup = TryHelloRetryGroup(hello.Extensions, out ushort group);
        bool hasCookie = TryExtension(hello.Extensions, ExtensionType.Cookie, out ReadOnlySpan<byte> cookie);
        if (!HelloRetryExtrasOk(hasGroup, hasCookie, group, output))
        {
            return;
        }

        if (TryExtension(hello.Extensions, ExtensionType.EncryptedClientHello, out ReadOnlySpan<byte> confirmation)
            && confirmation.Length != EchHelloRetryConfirmationLength)
        {
            // RFC 9849 section 6.2.1: an "encrypted_client_hello" in a HelloRetryRequest is either the
            // ECHHelloRetryRequest confirmation or eight random bytes from a server that did not decrypt.
            // Both are eight bytes, so any other length is a message the client must refuse with decode_error.
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return;
        }

        _hrrSeen = true;
        _selectedCipher = hello.CipherSuite;
        if (hasGroup)
        {
            _shareGroup = group;
        }

        _cookie = hasCookie ? cookie.ToArray() : null;
        if (_earlySent > 0)
        {
            _offeringEarly = false;
            EarlyDataAccepted = false;
            _replayEarlyAtApplication = true;
            _earlyWrite?.Dispose();
            _earlyWrite = null;
        }

        // RFC 8446 section 4.4.1: the message_hash entry uses the hash of the suite the retry selected.
        _transcript!.Retarget(retryHash);
        _transcript.ReplaceWithMessageHash();
        _transcript.Append(message);
        WriteClientHello(output);
        if (State == TlsEngineState.Closed)
        {
            return;
        }

        State = TlsEngineState.WaitServerHelloOrHrr;
    }

    private bool HelloRetryCipherOk(ServerHelloView hello, out HashAlgorithmName retryHash, TlsOutput output)
    {
        retryHash = default;
        if (!OfferedCipher(hello.CipherSuite)
            || !Suite(hello.CipherSuite, out retryHash, out _, out _)
            || (_psk is not null && hello.CipherSuite != CipherAes128GcmSha256))
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        return true;
    }

    private bool HelloRetryExtrasOk(bool hasGroup, bool hasCookie, ushort group, TlsOutput output)
    {
        if (!hasGroup && !hasCookie)
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        if (hasGroup && !ClientOfferedGroup(group))
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        if (hasGroup && group == _shareGroup)
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        return true;
    }

    private void OnCertificate(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.Certificate, bodyLength);
        if (!HandshakeMessages.TryReadCertificate(message, out CertificateView certificate, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        AcceptServerCertificate(certificate, message, output);
    }

    /// <summary>
    /// RFC 8879 <c>CompressedCertificate</c>. The decompressed bytes are parsed as the TLS 1.3 <c>Certificate</c>
    /// body and validated exactly as an uncompressed message would be. The handshake transcript keeps the
    /// <c>CompressedCertificate</c> bytes that went over the wire, never a synthesized <c>Certificate</c>.
    /// </summary>
    private void OnCompressedCertificate(int bodyLength, TlsOutput output)
    {
        if (!Offered(ExtensionType.CompressCertificate))
        {
            // RFC 8879 section 4 only replaces the Certificate message when the peer offered
            // compress_certificate. Without that offer the expected message was Certificate, so this
            // is unexpected_message whatever the body holds.
            Fail(output, AlertUnexpectedMessage);
            return;
        }

        byte[] message = Message(HandshakeType.CompressedCertificate, bodyLength);
        if (!HandshakeMessages.TryReadCompressedCertificate(message, out ushort algorithm, out int uncompressedLength, out ReadOnlySpan<byte> compressed, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (!OfferedCompressionAlgorithm(algorithm))
        {
            // RFC 8879 section 4: "The algorithm MUST be one of the algorithms listed in the peer's
            // compress_certificate extension."
            Fail(output, AlertIllegalParameter);
            return;
        }

        // RFC 8879 section 5 asks for the same size limit as an uncompressed message. The advertised
        // uncompressed_length is checked before anything is allocated, which is why it is on the wire.
        if (uncompressedLength > _maxHandshakeMessage)
        {
            Fail(output, (byte)HandshakeAlert.BadCertificate);
            return;
        }

        byte[] decoded = ArrayPool<byte>.Shared.Rent(uncompressedLength);
        try
        {
            if (!CertificateCompression.TryDecompress(algorithm, compressed, uncompressedLength, _maxHandshakeMessage, decoded, out _, out HandshakeAlert decompressAlert))
            {
                Fail(output, (byte)decompressAlert);
                return;
            }

            if (!HandshakeMessages.TryReadCertificateBody(decoded.AsSpan(0, uncompressedLength), out CertificateView certificate, out HandshakeAlert bodyAlert))
            {
                Fail(output, (byte)bodyAlert);
                return;
            }

            AcceptServerCertificate(certificate, message, output);
        }
        finally
        {
            // The chain validator and the leaf copy both own their bytes, so the plaintext goes now.
            CryptographicOperations.ZeroMemory(decoded.AsSpan(0, uncompressedLength));
            ArrayPool<byte>.Shared.Return(decoded, clearArray: true);
        }
    }

    /// <summary>
    /// The certificate checks shared by <c>Certificate</c> and <c>CompressedCertificate</c>, followed by the
    /// same chain evaluation. <paramref name="transcriptMessage"/> is the exact message that arrived, header included.
    /// </summary>
    private void AcceptServerCertificate(CertificateView certificate, byte[] transcriptMessage, TlsOutput output)
    {
        if (!certificate.RequestContext.IsEmpty)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (certificate.CertificateList.IsEmpty)
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return;
        }

        if (!CertificateEntriesAreOffered(certificate.CertificateList, out byte entryAlert))
        {
            Fail(output, entryAlert);
            return;
        }

        if (!HasLeafCertificate(certificate.CertificateList))
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return;
        }

        _transcript!.Append(transcriptMessage);
        _serverCheck?.Dispose();
        _serverCheck = TlsChainValidator.Evaluate(certificate.CertificateList, _serverName, TrustAnchors, serverCertificate: true, RevocationMode);
        AdoptParsedLeaf(_serverCheck);
        ServerCertificateErrors = _serverCheck.Errors;
        StapledOcspResponse = _serverCheck.StapledStatus;
        SignedCertificateTimestamps = _serverCheck.SignedCertificateTimestamps;

        State = TlsEngineState.WaitCertificateDecision;
        _paused = true;
        output.AddEvent(TlsEventKind.ServerCertificateReceived);
    }

    private bool OfferedCompressionAlgorithm(ushort algorithm)
    {
        for (int i = 0; i < _compressionAlgorithmCount; i++)
        {
            if (_compressionAlgorithms[i] == algorithm)
            {
                return true;
            }
        }

        return false;
    }

    private void OnCertificateVerify(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.CertificateVerify, bodyLength);
        if (!HandshakeMessages.TryReadCertificateVerify(message, out ushort scheme, out ReadOnlySpan<byte> signature, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (_remoteCertificate is null || !ClientAcceptsScheme(scheme))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (!VerifyServerSignature(scheme, signature))
        {
            Fail(output, AlertDecryptError);
            return;
        }

        _transcript!.Append(message);
        State = TlsEngineState.WaitFinished;
    }

    private void OnFinished(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.Finished, bodyLength);
        if (!HandshakeMessages.TryReadFinished(message, out ReadOnlySpan<byte> verifyData, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        int hashLength = HashLength;
        Span<byte> hash = stackalloc byte[48];
        Span<byte> expected = stackalloc byte[48];
        Span<byte> finishedKey = stackalloc byte[48];
        _transcript!.CurrentHash(hash);
        TlsKeySchedule.FinishedKey(_hash, _serverHandshakeSecret!.Span, finishedKey[..hashLength]);
        Mac(_hash, finishedKey[..hashLength], hash[..hashLength], expected[..hashLength]);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(finishedKey);
        if (!CryptographicOperations.FixedTimeEquals(expected[..hashLength], verifyData))
        {
            Fail(output, AlertDecryptError);
            return;
        }

        _transcript.Append(message);
        _transcript.CurrentHash(hash);
        _schedule!.AdvanceToMaster();
        Span<byte> clientApp = stackalloc byte[48];
        Span<byte> serverApp = stackalloc byte[48];
        Span<byte> exporter = stackalloc byte[48];
        _schedule.ApplicationTrafficSecret(true, hash[..hashLength], clientApp[..hashLength]);
        _schedule.ApplicationTrafficSecret(false, hash[..hashLength], serverApp[..hashLength]);
        _schedule.ExporterMaster(hash[..hashLength], exporter[..hashLength]);
        RememberTrafficSecrets(clientApp[..hashLength], serverApp[..hashLength], exporter[..hashLength]);
        if (EarlyDataAccepted && !DatagramTransport)
        {
            _transcript.Append(EndOfEarlyDataMessage);
        }

        ReadOnlySpan<byte> clientSettings = default;
        byte[]? settingsMessage = null;
        if (_replyApplicationSettings)
        {
            settingsMessage = ClientApplicationSettingsMessage();
            _transcript.Append(settingsMessage);
            clientSettings = settingsMessage;
        }

        ReadOnlySpan<byte> clientCertificate = default;
        ReadOnlySpan<byte> clientVerify = default;
        byte[]? certificateMessage = null;
        byte[]? verifyMessage = null;
        if (_certificateRequested)
        {
            if (ChooseLocalCertificate is not null)
            {
                LocalCertificate = ChooseLocalCertificate(_acceptableIssuers);
            }

            if (LocalCertificate is not null && ClientCertificateCanBeSigned())
            {
                certificateMessage = CertificateMessage(LocalCertificate);
                _transcript.Append(certificateMessage);
                _transcript.CurrentHash(hash);
                verifyMessage = SignClientCertificate(hash[..hashLength]);
                _transcript.Append(verifyMessage);
                clientCertificate = certificateMessage;
                clientVerify = verifyMessage;
                _sentClientCertificate = true;
            }
            else
            {
                _transcript.Append(EmptyCertificate);
                clientCertificate = EmptyCertificate;
            }

            _transcript.CurrentHash(hash);
        }
        else if (settingsMessage is not null || (EarlyDataAccepted && !DatagramTransport))
        {
            _transcript.CurrentHash(hash);
        }

        TlsKeySchedule.FinishedKey(_hash, _clientHandshakeSecret!.Span, finishedKey[..hashLength]);
        Mac(_hash, finishedKey[..hashLength], hash[..hashLength], expected[..hashLength]);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(finishedKey);
        SendClientFinished(output, expected[..hashLength], clientApp[..hashLength], serverApp[..hashLength], clientSettings, clientCertificate, clientVerify);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(clientApp);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(serverApp);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(exporter);
        _transcript.CurrentHash(hash);
        _resumptionMaster = new SecretBuffer(hashLength);
        _schedule.ResumptionMaster(hash[..hashLength], _resumptionMaster.Span);
        State = TlsEngineState.Connected;
        _endOfRecord = true;
        output.AddEvent(TlsEventKind.HandshakeCompleted);
    }

    private void OnTicket(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.NewSessionTicket, bodyLength);
        if (!HandshakeMessages.TryReadNewSessionTicket(message, out uint lifetime, out uint ageAdd, out ReadOnlySpan<byte> nonce, out ReadOnlySpan<byte> ticket, out ReadOnlySpan<byte> ticketExtensions, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (lifetime > 7 * 24 * 60 * 60)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        output.AddEvent(TlsEventKind.TicketReceived);
        if (_cache is null || _resumptionMaster is null || lifetime == 0 || ticket.Length > MaxStoredTicketBytes || _ticketsStored >= MaxTicketsStored)
        {
            return;
        }

        _ticketsStored++;
        uint maxEarly = 0;
        if (EnableEarlyData && TryExtension(ticketExtensions, ExtensionType.EarlyData, out ReadOnlySpan<byte> earlyBody))
        {
            if (earlyBody.Length != 4)
            {
                Fail(output, (byte)HandshakeAlert.DecodeError);
                return;
            }

            maxEarly = (uint)((earlyBody[0] << 24) | (earlyBody[1] << 16) | (earlyBody[2] << 8) | earlyBody[3]);
        }

        var psk = new byte[HashLength];
        TlsKeySchedule.ResumptionPsk(_hash, _resumptionMaster.Span, nonce, psk);
        _cache.Store(_serverName ?? string.Empty, ProfileName, new TlsResumptionTicket(new TlsResumptionTicket.TicketMaterial
        {
            Ticket = ticket.ToArray(),
            Lifetime = lifetime,
            AgeAdd = ageAdd,
            Nonce = nonce.ToArray(),
            Psk = psk,
            Cipher = _selectedCipher,
            IssuedUnixSeconds = Now(),
            MaxEarlyData = maxEarly,
        }));
    }

    private bool ClientCertificateCanBeSigned()
    {
        if (_certificateAllowsP256 && CanSignP256(LocalCertificate!))
        {
            return true;
        }

        if (!_certificateAllowsRsaPss)
        {
            return false;
        }

        return CertificateKeys.HasUsableRsaKey(LocalCertificate!, _algorithmPolicy);
    }

    private byte[] SignClientCertificate(ReadOnlySpan<byte> hash)
    {
        Span<byte> content = stackalloc byte[64 + 33 + 1 + hash.Length];
        content[..64].Fill(0x20);
        "TLS 1.3, client CertificateVerify"u8.CopyTo(content[64..]);
        content[64 + 33] = 0;
        hash.CopyTo(content[(64 + 33 + 1)..]);
        if (_certificateAllowsP256 && CanSignP256(LocalCertificate!))
        {
            ECDsa key = CertificateKeys.BorrowEcdsa(LocalCertificate!)!;
            try
            {
                byte[] signature = key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                return CertificateVerifyMessage(0x0403, signature);
            }
            finally
            {
                CertificateKeys.ReturnEcdsa(LocalCertificate!, key);
            }
        }

        RSA rsa = CertificateKeys.Rsa(LocalCertificate!)!;
        try
        {
            byte[] rsaSignature = rsa.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            return CertificateVerifyMessage(0x0804, rsaSignature);
        }
        finally
        {
            CertificateKeys.ReturnRsa(LocalCertificate!, rsa);
        }
    }

    private static bool CanSignP256(X509Certificate2 certificate)
    {
        return CertificateKeys.HasEcdsa(certificate) && CertificateKeys.EcdsaScheme(certificate) == 0x0403;
    }

    private static readonly byte[] H2ApplicationSettings =
    [
        0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        0x00, 0x02, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x04, 0x00, 0x60, 0x00, 0x00,
        0x00, 0x06, 0x00, 0x04, 0x00, 0x00,
        0x7A, 0x9A, 0xE3, 0x59, 0x0A, 0x45,
    ];

    private static byte[] ClientApplicationSettingsMessage()
    {
        ReadOnlySpan<byte> settings = H2ApplicationSettings;
        int extensionsLength = 4 + settings.Length;
        int bodyLength = 2 + extensionsLength;
        var message = new byte[4 + bodyLength];
        message[0] = (byte)HandshakeType.EncryptedExtensions;
        message[1] = (byte)(bodyLength >> 16);
        message[2] = (byte)(bodyLength >> 8);
        message[3] = (byte)bodyLength;
        message[4] = (byte)(extensionsLength >> 8);
        message[5] = (byte)extensionsLength;
        message[6] = (byte)(ExtensionType.ApplicationSettings >> 8);
        message[7] = unchecked((byte)ExtensionType.ApplicationSettings);
        message[8] = (byte)(settings.Length >> 8);
        message[9] = (byte)settings.Length;
        settings.CopyTo(message.AsSpan(10));
        return message;
    }

    private void SendClientFinished(TlsOutput output, ReadOnlySpan<byte> verifyData, ReadOnlySpan<byte> clientApp, ReadOnlySpan<byte> serverApp, ReadOnlySpan<byte> clientSettings, ReadOnlySpan<byte> clientCertificate, ReadOnlySpan<byte> clientVerify)
    {
        Span<byte> finished = stackalloc byte[4 + 48];
        finished[0] = (byte)HandshakeType.Finished;
        finished[1] = (byte)(verifyData.Length >> 16);
        finished[2] = (byte)(verifyData.Length >> 8);
        finished[3] = (byte)verifyData.Length;
        verifyData.CopyTo(finished[4..]);
        _transcript!.Append(finished[..(4 + verifyData.Length)]);
        if (DatagramTransport)
        {
            if (!clientSettings.IsEmpty)
            {
                output.AddDatagram(2, clientSettings);
            }

            if (!clientCertificate.IsEmpty)
            {
                output.AddDatagram(2, clientCertificate);
            }

            if (!clientVerify.IsEmpty)
            {
                output.AddDatagram(2, clientVerify);
            }

            output.AddDatagram(2, finished[..(4 + verifyData.Length)]);
            return;
        }

        if (EarlyDataAccepted && _earlyWrite is not null)
        {
            var encrypted = new byte[64];
            int written = _earlyWrite.Protect(22, EndOfEarlyDataMessage, encrypted);
            output.AddBytes(encrypted.AsSpan(0, written));
            _earlyWrite.Dispose();
            _earlyWrite = null;
        }

        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        // InstallHandshakeKeys already built the client handshake write protector, and nothing has sealed a
        // record with it yet, so the Finished flight uses it directly instead of deriving the same key again.
        output.AddBytes([20, 3, 3, 0, 1, 1]);
        if (!clientSettings.IsEmpty)
        {
            ProtectHandshakeRecord(output, clientSettings);
        }

        if (!clientCertificate.IsEmpty)
        {
            ProtectHandshakeRecord(output, clientCertificate);
        }

        if (!clientVerify.IsEmpty)
        {
            ProtectHandshakeRecord(output, clientVerify);
        }

        ProtectHandshakeRecord(output, finished[..(4 + verifyData.Length)]);
        _write?.Dispose();
        _read?.Dispose();
        TlsKeySchedule.DeriveTrafficKeys(_hash, serverApp, key[.._keyLength], iv);
        _read = new TlsRecordProtector(_aead, key[.._keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        TlsKeySchedule.DeriveTrafficKeys(_hash, clientApp, key[.._keyLength], iv);
        _write = new TlsRecordProtector(_aead, key[.._keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(key);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(iv);
        if (!DatagramTransport)
        {
            WriteEarlyFallback(output);
        }
    }

    private void WriteEarlyFallback(TlsOutput output)
    {
        if (_earlyPlaintext is null)
        {
            return;
        }

        int from;
        if (EarlyDataAccepted)
        {
            from = _earlySent;
        }
        else if (_replayEarlyAtApplication)
        {
            from = 0;
        }
        else
        {
            from = _earlyPlaintext.Length;
        }
        if (from >= _earlyPlaintext.Length)
        {
            return;
        }

        WriteProtectedRecords(output, 23, _earlyPlaintext.AsSpan(from));
    }

    private void InstallClientEarlyKeys()
    {
        int hashLength = HashLength;
        Span<byte> hash = stackalloc byte[48];
        _transcript!.CurrentHash(hash);
        Span<byte> secret = stackalloc byte[48];
        _schedule!.DeriveEarly("c e traffic"u8, hash[..hashLength], secret[..hashLength]);
        _earlyTraffic?.Dispose();
        _earlyTraffic = new SecretBuffer(hashLength);
        secret[..hashLength].CopyTo(_earlyTraffic.Span);
        if (!DatagramTransport)
        {
            Span<byte> key = stackalloc byte[32];
            Span<byte> iv = stackalloc byte[12];
            TlsKeySchedule.DeriveTrafficKeys(_hash, secret[..hashLength], key[.._keyLength], iv);
            _earlyWrite?.Dispose();
            _earlyWrite = new TlsRecordProtector(_aead, key[.._keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(iv);
        }

        CryptographicOperations.ZeroMemory(secret);
    }

    private void WriteEarlyRecords(TlsOutput output, ReadOnlySpan<byte> plaintext) =>
        WriteWith(_earlyWrite, output, 23, plaintext);

    private void WriteProtectedRecords(TlsOutput output, byte contentType, ReadOnlySpan<byte> plaintext) =>
        WriteWith(_write, output, contentType, plaintext);

    private static void WriteWith(TlsRecordProtector? protector, TlsOutput output, byte contentType, ReadOnlySpan<byte> plaintext)
    {
        while (!plaintext.IsEmpty)
        {
            int count = Math.Min(plaintext.Length, TlsRecordProtector.MaxPlaintext);
            byte[] encrypted = ArrayPool<byte>.Shared.Rent(count + 64);
            try
            {
                int written = protector!.Protect(contentType, plaintext[..count], encrypted);
                output.AddBytes(encrypted.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(encrypted);
            }

            plaintext = plaintext[count..];
        }
    }

    private void ProtectHandshakeRecord(TlsOutput output, ReadOnlySpan<byte> plaintext)
    {
        byte[] encrypted = ArrayPool<byte>.Shared.Rent(plaintext.Length + 64);
        try
        {
            int written = _write!.Protect(22, plaintext, encrypted);
            output.AddBytes(encrypted.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(encrypted);
        }
    }

    private void WriteProfileHello(TlsOutput output)
    {
        TlsFingerprintProfile profile = FingerprintProfile!;
        var shares = new Dictionary<ushort, byte[]>();
        TlsFingerprintFidelity fidelity = profile.EffectiveFidelity(_algorithmPolicy);
        AddProfileShares(shares, fidelity);
        // A byte[] converts to a non-null ReadOnlyMemory<byte> even when it is null, so the null case is
        // written as an explicit nullable rather than an implicit conversion of a conditional.
        ReadOnlyMemory<byte>? transportParameters = DatagramTransport && LocalTransportParameters is { Length: > 0 } encoded
            ? encoded
            : (ReadOnlyMemory<byte>?)null;
        var context = new ClientHelloContext
        {
            ServerName = _serverName,
            ApplicationProtocols = ApplicationProtocols is { Length: > 0 } ? ApplicationProtocols : [],
            KeyShares = shares,
            HelloRetryState = _profileRetry,
            AnswersHelloRetry = _hrrSeen,
            QuicTransportParameters = transportParameters,
        };
        PooledBufferWriter flight = _flightWriter ??= new PooledBufferWriter();
        flight.Clear();
        try
        {
            profile.BuildClientHello(context, flight, _algorithmPolicy);
        }
        catch (InvalidOperationException)
        {
            Fail(output, AlertInternalError);
            return;
        }

        _profileRetry = context.HelloRetryState;
        if (!TryJoinHandshake(flight.WrittenSpan, out byte[] handshake) || !RememberProfileHello(handshake))
        {
            Fail(output, AlertInternalError);
            return;
        }

        _transcript!.Append(handshake);
        if (DatagramTransport)
        {
            // RFC 9001 section 4: the CRYPTO stream carries the raw handshake message, with no TLS record header.
            output.AddDatagram(0, handshake);
            return;
        }

        output.AddBytes(flight.WrittenSpan);
    }

    private void AddProfileShares(Dictionary<ushort, byte[]> shares, TlsFingerprintFidelity fidelity)
    {
        if (fidelity == TlsFingerprintFidelity.ReducedFipsPolicy)
        {
            EnsureShare();
            return;
        }

        if (_hrrSeen)
        {
            // The server named the group it wants. The retry carries that one share and nothing else.
            EnsureShare();
            byte[] requested = new byte[_publicLength];
            _share!.WritePublicKey(requested);
            shares[_shareGroup] = requested;
            return;
        }

        _shareGroup = (ushort)NamedGroup.X25519;

        EnsureShare();
        byte[] x25519 = new byte[_publicLength];
        _share!.WritePublicKey(x25519);
        shares[(ushort)NamedGroup.X25519] = x25519;
        if (fidelity != TlsFingerprintFidelity.Full)
        {
            return;
        }

        if (_extraShare is null || _extraGroup != (ushort)NamedGroup.X25519MlKem768)
        {
            _extraShare?.Dispose();
            IKeyExchangeGroup hybrid = KeyExchangeGroups.Create(NamedGroup.X25519MlKem768);
            _extraShare = hybrid.GenerateKeyShare(_entropy);
            _extraGroup = (ushort)NamedGroup.X25519MlKem768;
        }

        byte[] hybridPublic = new byte[HybridKeyExchange.ClientShareLength];
        _extraShare.WritePublicKey(hybridPublic);
        shares[_extraGroup] = hybridPublic;
    }

    private bool TryJoinHandshake(ReadOnlySpan<byte> flight, out byte[] handshake)
    {
        handshake = [];
        if (flight.IsEmpty)
        {
            return false;
        }

        if (DatagramTransport)
        {
            // A datagram hello is one raw handshake message. RFC 9001 section 4 puts no TLS record around it.
            int length = (flight[0] == (byte)HandshakeType.ClientHello && flight.Length >= 4)
                ? (flight[1] << 16) | (flight[2] << 8) | flight[3]
                : -1;
            if (length < 4 || flight.Length != 4 + length)
            {
                return false;
            }

            handshake = flight.ToArray();
            return true;
        }

        PooledBufferWriter joined = _joinWriter ??= new PooledBufferWriter();
        joined.Clear();
        int offset = 0;

        while (offset < flight.Length)
        {
            if (flight.Length - offset < 5 || flight[offset] != 22)
            {
                return false;
            }

            int length = (flight[offset + 3] << 8) | flight[offset + 4];
            if (length <= 0 || flight.Length - offset < 5 + length)
            {
                return false;
            }

            joined.Write(flight.Slice(offset + 5, length));
            offset += 5 + length;
        }

        handshake = joined.WrittenSpan.ToArray();
        return handshake.Length > 0;
    }

    private bool RememberProfileHello(ReadOnlySpan<byte> handshake)
    {
        if (handshake.Length < 44 || handshake[0] != (byte)HandshakeType.ClientHello)
        {
            return false;
        }

        handshake.Slice(6, 32).CopyTo(_clientRandom);
        int sessionLength = handshake[38];
        if (DatagramTransport)
        {
            // RFC 9001 section 8.4: a QUIC ClientHello has an empty legacy session id, because QUIC
            // carries resumption in 0-RTT and there is no middlebox compatibility mode to satisfy.
            if (sessionLength != 0)
            {
                return false;
            }
        }
        else if (sessionLength != _legacySessionId.Length || handshake.Length < 39 + sessionLength + 2)
        {
            return false;
        }
        else
        {
            handshake.Slice(39, sessionLength).CopyTo(_legacySessionId);
        }
        int pos = 39 + sessionLength;
        if (!TryReadU16(handshake, pos, out int cipherBytes)
            || cipherBytes < 2
            || (cipherBytes & 1) != 0
            || handshake.Length < pos + 2 + cipherBytes)
        {
            return false;
        }

        var ciphers = new ushort[cipherBytes / 2];
        int cipherAt = pos + 2;
        for (int i = 0; i < ciphers.Length; i++)
        {
            ciphers[i] = (ushort)((handshake[cipherAt] << 8) | handshake[cipherAt + 1]);
            cipherAt += 2;
        }

        _offeredCiphers = ciphers;
        pos += 2 + cipherBytes;
        if ((uint)pos >= (uint)handshake.Length)
        {
            return false;
        }

        int compression = handshake[pos];
        pos += 1 + compression;
        if (!TryReadU16(handshake, pos, out int extensionBytes))
        {
            return false;
        }

        pos += 2;
        int end = pos + extensionBytes;
        if (end != handshake.Length)
        {
            return false;
        }

        return RememberOfferedTypes(handshake, pos, end);
    }

    private bool RememberOfferedTypes(ReadOnlySpan<byte> handshake, int pos, int end)
    {
        _offeredCount = 0;
        _compressionAlgorithmCount = 0;
        while (pos < end)
        {
            if (!TryReadU16(handshake, pos, out int type) || !TryReadU16(handshake, pos + 2, out int body))
            {
                return false;
            }

            if (_offeredCount == _offered.Length)
            {
                return false;
            }

            _offered[_offeredCount++] = (ushort)type;
            // A body that runs past the extension block is refused by the pos == end check below, and the
            // slice is bounded so a malformed hello never throws out of the handshake.
            if (type == ExtensionType.CompressCertificate && pos + 4 + body <= end)
            {
                // A body the engine cannot read yields no algorithms, so the client still offered
                // compress_certificate but any compressed answer is refused rather than decoded with an
                // algorithm that was never listed.
                HandshakeMessages.TryReadCompressionAlgorithms(handshake.Slice(pos + 4, body), _compressionAlgorithms, out _compressionAlgorithmCount);
            }

            pos += 4 + body;
        }

        return pos == end;
    }

    private int HashLength => _hash == HashAlgorithmName.SHA384 ? 48 : 32;

    private static bool TryReadU16(ReadOnlySpan<byte> bytes, int offset, out int value)
    {
        value = 0;
        if (offset < 0 || bytes.Length - offset < 2)
        {
            return false;
        }

        value = (bytes[offset] << 8) | bytes[offset + 1];
        return true;
    }

    private byte[]? BuildClientHello()
    {
        _offeredCount = 0;
        Span<byte> share = stackalloc byte[128];
        _share!.WritePublicKey(share[.._publicLength]);
        int capacity = ClientHelloCapacity();
        if (capacity > 16000)
        {
            return null;
        }

        var buffer = new byte[capacity];
        TlsWriter writer = TlsWriter.Over(buffer);
        if (!TryWriteClientHelloHeader(ref writer, out int lengthAt, out int extensionsLengthAt)
            || !TryWriteClientHelloExtensions(ref writer, share[.._publicLength])
            || !writer.TryPatchLength(extensionsLengthAt, 2)
            || !writer.TryPatchLength(lengthAt, 3))
        {
            return null;
        }

        var hello = new byte[writer.Written];
        buffer.AsSpan(0, writer.Written).CopyTo(hello);
        return hello;
    }

    private int ClientHelloCapacity()
    {
        int variable = _publicLength + (_cookie?.Length ?? 0) + (_serverName?.Length ?? 0) + (_ticketIdentity?.Length ?? 0);
        if (DatagramTransport)
        {
            variable += (LocalTransportParameters?.Length ?? 0) + 4;
        }

        if (ApplicationProtocols is { Length: > 0 } protocols)
        {
            foreach (string protocol in protocols)
            {
                variable += protocol.Length + 1;
            }
        }

        return 768 + variable;
    }

    private bool TryWriteClientHelloHeader(ref TlsWriter writer, out int lengthAt, out int extensionsLengthAt)
    {
        lengthAt = 0;
        extensionsLengthAt = 0;
        if (!writer.TryWriteUInt8((byte)HandshakeType.ClientHello) || !writer.TryReserveLength(3, out lengthAt))
        {
            return false;
        }

        ReadOnlySpan<byte> sessionId = DatagramTransport ? ReadOnlySpan<byte>.Empty : _legacySessionId;
        return writer.TryWriteUInt16(0x0303)
            && writer.TryWrite(_clientRandom)
            && writer.TryWriteVector8(sessionId)
            && writer.TryWriteVector16([0x13, 0x01])
            && writer.TryWriteVector8([0])
            && writer.TryReserveLength(2, out extensionsLengthAt);
    }

    private bool TryWriteClientHelloExtensions(ref TlsWriter writer, scoped ReadOnlySpan<byte> share)
    {
        return TryWriteClientHelloGroups(ref writer)
            && TryWriteClientHelloIdentity(ref writer, share)
            && TryWriteClientHelloTransport(ref writer);
    }

    private bool TryWriteClientHelloGroups(ref TlsWriter writer)
    {
        ReadOnlySpan<byte> groups = _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly
            ? [0x00, 0x04, 0x00, 0x17, 0x00, 0x18]
            : [0x00, 0x04, 0x00, 0x1D, 0x00, 0x17];
        ReadOnlySpan<byte> signatures = _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly
            ? [0x00, 0x0A, 0x04, 0x03, 0x05, 0x03, 0x08, 0x04, 0x08, 0x05, 0x08, 0x06]
            : [0x00, 0x08, 0x04, 0x03, 0x05, 0x03, 0x08, 0x04, 0x08, 0x05];
        return WriteOffered(ref writer, ExtensionType.SupportedGroups, groups)
            && WriteOffered(ref writer, ExtensionType.SignatureAlgorithms, signatures)
            && WriteOffered(ref writer, ExtensionType.SupportedVersions, [0x02, 0x03, 0x04]);
    }

    private bool TryWriteClientHelloIdentity(ref TlsWriter writer, scoped ReadOnlySpan<byte> share)
    {
        if (!WriteKeyShare(ref writer, share.ToArray()))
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

        if (OfferApplicationSettings && !WriteOffered(ref writer, ExtensionType.ApplicationSettings, []))
        {
            return false;
        }

        return true;
    }

    private bool TryWriteClientHelloTransport(ref TlsWriter writer)
    {
        if (DatagramTransport
            && (LocalTransportParameters is null
                || !WriteOffered(ref writer, ExtensionType.QuicTransportParameters, LocalTransportParameters)))
        {
            return false;
        }

        if (OfferingEarlyData() && !WriteOffered(ref writer, ExtensionType.EarlyData, []))
        {
            return false;
        }

        if (!TryWriteClientHelloStatus(ref writer))
        {
            return false;
        }

        // RFC 8446 section 4.2.9: psk_key_exchange_modes is what tells a server this client can present a
        // ticket on a later handshake. It is offered whenever a cache could store one, not only when a ticket
        // is already in hand: a server only issues NewSessionTicket to a client that could use it, so a
        // first handshake without this extension can never be resumed. It has to precede pre_shared_key,
        // which is required to be the final extension of the hello.
        if ((_cache is not null || _psk is not null)
            && !OfferedPskModes.IsEmpty
            && !WriteOffered(ref writer, ExtensionType.PskKeyExchangeModes, OfferedPskModes))
        {
            return false;
        }

        if (_psk is not null && !OfferedPskModes.IsEmpty && !WritePreSharedKey(ref writer))
        {
            return false;
        }

        return true;
    }

    private bool TryWriteClientHelloStatus(ref TlsWriter writer)
    {
        if (OfferStatusRequest
            && (!WriteOffered(ref writer, ExtensionType.StatusRequest, [1, 0, 0, 0, 0])
                || !WriteOffered(ref writer, ExtensionType.SignedCertificateTimestamp, [])))
        {
            return false;
        }

        return true;
    }

    private bool WriteKeyShare(ref TlsWriter writer, ReadOnlySpan<byte> share)
    {
        var body = new byte[2 + 2 + 2 + share.Length];
        body[0] = (byte)((2 + 2 + share.Length) >> 8);
        body[1] = (byte)(2 + 2 + share.Length);
        body[2] = (byte)(_shareGroup >> 8);
        body[3] = (byte)_shareGroup;
        body[4] = (byte)(share.Length >> 8);
        body[5] = (byte)share.Length;
        share.CopyTo(body.AsSpan(6));
        return WriteOffered(ref writer, ExtensionType.KeyShare, body);
    }

    private bool WritePreSharedKey(ref TlsWriter writer)
    {
        uint age = ObfuscatedAge();
        int identities = 2 + _ticketIdentity!.Length + 4;
        int binders = 1 + 32;
        var body = new byte[2 + identities + 2 + binders];
        int offset = 0;
        body[offset++] = (byte)(identities >> 8);
        body[offset++] = (byte)identities;
        body[offset++] = (byte)(_ticketIdentity.Length >> 8);
        body[offset++] = (byte)_ticketIdentity.Length;
        _ticketIdentity.CopyTo(body.AsSpan(offset));
        offset += _ticketIdentity.Length;
        body[offset++] = (byte)(age >> 24);
        body[offset++] = (byte)(age >> 16);
        body[offset++] = (byte)(age >> 8);
        body[offset++] = (byte)age;
        body[offset++] = 0;
        body[offset++] = (byte)(1 + 32);
        body[offset] = 32;
        return WriteOffered(ref writer, ExtensionType.PreSharedKey, body);
    }

    private void PatchBinder(byte[] hello)
    {
        const int binderTail = 2 + 1 + 32;
        Span<byte> hash = stackalloc byte[32];
        _transcript!.Append(hello.AsSpan(0, hello.Length - binderTail));
        _transcript.CurrentHash(hash);
        ReadOnlySpan<byte> empty = TlsHkdf.EmptyHash(HashAlgorithmName.SHA256);
        Span<byte> binderKey = stackalloc byte[32];
        Span<byte> finishedKey = stackalloc byte[32];
        _schedule!.DeriveEarly("res binder"u8, empty, binderKey);
        TlsKeySchedule.FinishedKey(HashAlgorithmName.SHA256, binderKey, finishedKey);
        HMACSHA256.HashData(finishedKey, hash, hello.AsSpan(hello.Length - 32));
        _transcript.Append(hello.AsSpan(hello.Length - binderTail));
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(binderKey);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(finishedKey);
    }

    private void EnsureShare()
    {
        if (_share is not null && _generatedGroup == _shareGroup)
        {
            return;
        }

        _share?.Dispose();
        IKeyExchangeGroup group = KeyExchangeGroups.Create((NamedGroup)_shareGroup);
        _publicLength = group.PublicKeyLength;
        _share = group.GenerateKeyShare(_entropy);
        _generatedGroup = _shareGroup;
    }

    private void LoadTicket()
    {
        if (_cache is null || !_cache.TryGet(_serverName ?? string.Empty, ProfileName, Now(), out TlsResumptionTicket ticket))
        {
            return;
        }

        if (ticket.CipherSuite != CipherAes128GcmSha256 || ticket.Ticket.Length > MaxStoredTicketBytes)
        {
            if (ticket.Ticket.Length > MaxStoredTicketBytes)
            {
                _cache.Forget(_serverName ?? string.Empty, ProfileName);
            }

            return;
        }

        _psk = (byte[])ticket.Psk.Clone();
        _ticketIdentity = (byte[])ticket.Ticket.Clone();
        _ticketAgeAdd = ticket.AgeAdd;
        _ticketIssued = ticket.IssuedUnixSeconds;
        _ticketMaxEarlyData = ticket.MaxEarlyData;
    }

    private bool OfferingEarlyData() =>
        EnableEarlyData &&
        FingerprintProfile is null &&
        !_hrrSeen &&
        _psk is not null &&
        _ticketMaxEarlyData > 0 &&
        _earlyPlaintext is { Length: > 0 };

    private bool TrySelectedPreSharedKey(ReadOnlySpan<byte> extensions, out bool selected, out byte alert)
    {
        selected = false;
        alert = 0;
        if (!TryExtension(extensions, ExtensionType.PreSharedKey, out ReadOnlySpan<byte> body))
        {
            return true;
        }

        if (_psk is null || body.Length != 2 || ((body[0] << 8) | body[1]) != 0)
        {
            alert = AlertIllegalParameter;
            return false;
        }

        selected = true;
        return true;
    }

    private bool TrySharedSecret(ReadOnlySpan<byte> extensions, out byte[]? secret)
    {
        secret = null;
        if (!TryExtension(extensions, ExtensionType.KeyShare, out ReadOnlySpan<byte> body))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt16(out ushort group) || !reader.TryReadVector16(out ReadOnlySpan<byte> key) || reader.Remaining != 0)
        {
            secret = [];
            return false;
        }

        if (!TlsAlgorithmSet.AllowsGroup(_algorithmPolicy, group))
        {
            secret = [];
            return false;
        }

        if (group == _extraGroup && _extraShare is not null && group != _shareGroup)
        {
            _share?.Dispose();
            _share = _extraShare;
            _extraShare = null;
            _shareGroup = group;
            _generatedGroup = group;
        }

        if (group != _shareGroup)
        {
            _share?.Dispose();
            _share = null;
            _extraShare?.Dispose();
            _extraShare = null;
            secret = [];
            return false;
        }

        secret = new byte[KeyExchangeGroups.Create((NamedGroup)_shareGroup).SharedSecretLength];
        bool agreed = _share!.TryComputeSharedSecret(key, secret, out int written) && written == secret.Length;
        // The shared secret is the only value the key schedule needs. The ephemeral share, including
        // the ML-KEM decapsulation key, is dead as soon as that secret exists.
        _share.Dispose();
        _share = null;
        _extraShare?.Dispose();
        _extraShare = null;
        if (!agreed)
        {
            CryptographicOperations.ZeroMemory(secret);
            secret = [];
            return false;
        }

        return true;
    }

    private bool VerifyServerSignature(ushort scheme, ReadOnlySpan<byte> signature)
    {
        X509Certificate2? certificate = _remoteCertificate;
        if (certificate is null)
        {
            return false;
        }

        int hashLength = HashLength;
        Span<byte> hash = stackalloc byte[48];
        _transcript!.CurrentHash(hash);
        Span<byte> content = stackalloc byte[64 + 33 + 1 + 48];
        content[..64].Fill(0x20);
        "TLS 1.3, server CertificateVerify"u8.CopyTo(content[64..]);
        hash[..hashLength].CopyTo(content[(64 + 33 + 1)..]);
        return TlsCertificateVerifier.Verify(certificate, scheme, content[..(64 + 33 + 1 + hashLength)], signature);
    }

    private static bool HasLeafCertificate(ReadOnlySpan<byte> list)
    {
        TlsReader reader = new(list);
        return reader.TryReadVector24(out ReadOnlySpan<byte> certificate) && !certificate.IsEmpty;
    }

    private bool ClientOfferedGroup(ushort group)
    {
        if (_algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly)
        {
            return group is (ushort)NamedGroup.Secp256r1 or (ushort)NamedGroup.Secp384r1;
        }

        if (FingerprintProfile is not null)
        {
            // A profile advertises P-384 as well over a stream, so a server may name it in a HelloRetryRequest.
            // A datagram hello does not advertise it, and the engine would refuse a group it never offered.
            return DatagramTransport
                ? group is (ushort)NamedGroup.X25519 or (ushort)NamedGroup.Secp256r1 or (ushort)NamedGroup.X25519MlKem768
                : group is (ushort)NamedGroup.X25519 or (ushort)NamedGroup.Secp256r1 or (ushort)NamedGroup.Secp384r1;
        }

        return group is (ushort)NamedGroup.X25519 or (ushort)NamedGroup.Secp256r1;
    }

    private bool OfferedCipher(ushort suite)
    {
        ushort[] offered = _offeredCiphers;
        for (int i = 0; i < offered.Length; i++)
        {
            if (offered[i] == suite)
            {
                return true;
            }
        }

        return false;
    }

    private bool ClientAcceptsScheme(ushort scheme)
    {
        if (_algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly)
        {
            return TlsAlgorithmSet.AllowsSignature(_algorithmPolicy, scheme);
        }

        return scheme is 0x0403 or 0x0503 or 0x0804 or 0x0805;
    }

    private static bool TryServerVersion(ServerHelloView hello, out byte alert, out bool legacyServer)
    {
        alert = 0;
        legacyServer = false;
        bool sentinel = hello.Random[^8..].SequenceEqual(DowngradeTls12) || hello.Random[^8..].SequenceEqual(DowngradeTls11);
        if (!TryExtension(hello.Extensions, ExtensionType.SupportedVersions, out ReadOnlySpan<byte> version))
        {
            if (sentinel)
            {
                alert = AlertIllegalParameter;
                return false;
            }

            legacyServer = true;
            return false;
        }

        if (version.Length != 2)
        {
            alert = (byte)HandshakeAlert.DecodeError;
            return false;
        }

        if (version[0] != 3 || version[1] != 4 || sentinel)
        {
            alert = AlertIllegalParameter;
            return false;
        }

        return true;
    }

    private void OnEncryptedExtensions(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.EncryptedExtensions, bodyLength);
        if (!HandshakeMessages.TryReadEncryptedExtensions(message, out ReadOnlySpan<byte> extensions, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (!ResponseExtensionsAreOffered(extensions, false, out byte extensionAlert))
        {
            Fail(output, extensionAlert);
            return;
        }

        if (!TryRememberSelectedProtocol(extensions, out byte protocolAlert))
        {
            Fail(output, protocolAlert);
            return;
        }

        if (TryExtension(extensions, ExtensionType.ApplicationSettings, out _)
            || TryExtension(extensions, ExtensionType.ApplicationSettingsLegacy, out _))
        {
            // The fingerprint hello offers ALPS for h2. A server that accepts it requires the
            // client settings in a handshake EncryptedExtensions before Finished, or it rejects
            // the first application record.
            if (_selectedAlpn != "h2")
            {
                Fail(output, AlertIllegalParameter);
                return;
            }

            _replyApplicationSettings = true;
        }

        bool acceptedEarly = TryExtension(extensions, ExtensionType.EarlyData, out ReadOnlySpan<byte> earlyIndication) && earlyIndication.IsEmpty;
        if (_offeringEarly && acceptedEarly)
        {
            EarlyDataAccepted = true;
        }
        else if (_offeringEarly)
        {
            EarlyDataAccepted = false;
            _replayEarlyAtApplication = true;
            _earlyWrite?.Dispose();
            _earlyWrite = null;
        }
        else if (acceptedEarly)
        {
            Fail(output, (byte)HandshakeAlert.UnsupportedExtension);
            return;
        }

        if (TryExtension(extensions, ExtensionType.QuicTransportParameters, out ReadOnlySpan<byte> transportParameters))
        {
            PeerTransportParameters = transportParameters.ToArray();
        }
        else if (DatagramTransport)
        {
            Fail(output, AlertMissingExtension);
            return;
        }

        if (TryExtension(extensions, ExtensionType.EncryptedClientHello, out ReadOnlySpan<byte> retryConfigs)
            && !HandshakeMessages.TryValidateEchConfigList(retryConfigs))
        {
            // RFC 9849 section 6.2.2: a client that offered ECH as GREASE checks the syntax and ignores the
            // value. It reports decode_error when the retry_configs do not parse, and never stores them.
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return;
        }

        _transcript!.Append(message);
        State = _pskSelected ? TlsEngineState.WaitFinished : TlsEngineState.WaitCertificateRequestOrCertificate;
    }

    private void OnCertificateRequest(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.CertificateRequest, bodyLength);
        if (!HandshakeMessages.TryReadCertificateRequest(message, out ReadOnlySpan<byte> context, out ReadOnlySpan<byte> extensions, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (!context.IsEmpty)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (!TryExtension(extensions, ExtensionType.SignatureAlgorithms, out ReadOnlySpan<byte> schemes))
        {
            Fail(output, AlertMissingExtension);
            return;
        }

        if (!CertificateRequestExtensionsAreAcceptable(extensions, out byte extensionAlert))
        {
            Fail(output, extensionAlert);
            return;
        }

        if (!TryListedScheme(schemes, 0x0403, out bool listedP256)
            || !TryListedScheme(schemes, 0x0804, out bool listedRsaPss))
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return;
        }

        _certificateRequested = true;
        _certificateAllowsP256 = listedP256;
        _certificateAllowsRsaPss = listedRsaPss;
        _acceptableIssuers = ReadCertificateAuthorities(extensions);
        _transcript!.Append(message);
        State = TlsEngineState.WaitCertificate;
    }

    private bool CertificateRequestExtensionsAreAcceptable(ReadOnlySpan<byte> extensions, out byte alert)
    {
        alert = 0;
        TlsReader reader = new(extensions);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadUInt16(out ushort type) || !reader.TryReadVector16(out _))
            {
                alert = (byte)HandshakeAlert.DecodeError;
                return false;
            }

            // These are the server's request, not a response to the ClientHello.
            // compress_certificate is legal on this message. OpenSSL 3.5.5 sends it
            // when the ClientHello did not, and an uncompressed certificate still satisfies it.
            if (type is ExtensionType.SignatureAlgorithms
                or ExtensionType.SignatureAlgorithmsCert
                or ExtensionType.CertificateAuthorities
                or ExtensionType.OidFilters
                or ExtensionType.CompressCertificate)
            {
                continue;
            }

            if (!Offered(type))
            {
                alert = (byte)HandshakeAlert.UnsupportedExtension;
                return false;
            }
        }

        return true;
    }

    private bool ResponseExtensionsAreOffered(ReadOnlySpan<byte> extensions, bool allowCookie, out byte alert)
    {
        alert = 0;
        TlsReader reader = new(extensions);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadUInt16(out ushort type) || !reader.TryReadVector16(out _))
            {
                alert = (byte)HandshakeAlert.DecodeError;
                return false;
            }

            if (allowCookie && type == ExtensionType.Cookie)
            {
                continue;
            }

            if (!Offered(type))
            {
                alert = (byte)HandshakeAlert.UnsupportedExtension;
                return false;
            }
        }

        return true;
    }

    private bool CertificateEntriesAreOffered(ReadOnlySpan<byte> list, out byte alert)
    {
        alert = 0;
        TlsReader reader = new(list);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadVector24(out _) || !reader.TryReadVector16(out ReadOnlySpan<byte> extensions))
            {
                alert = (byte)HandshakeAlert.DecodeError;
                return false;
            }

            if (!ResponseExtensionsAreOffered(extensions, false, out alert))
            {
                return false;
            }
        }

        return true;
    }

    private bool Offered(ushort type)
    {
        for (int i = 0; i < _offeredCount; i++)
        {
            if (_offered[i] == type)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryListedScheme(ReadOnlySpan<byte> body, ushort scheme, out bool listed)
    {
        listed = false;
        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> list) || reader.Remaining != 0 || (list.Length & 1) != 0)
        {
            return false;
        }

        for (int i = 0; i + 1 < list.Length; i += 2)
        {
            if (((list[i] << 8) | list[i + 1]) == scheme)
            {
                listed = true;
            }
        }

        return true;
    }

    private static bool TryHelloRetryGroup(ReadOnlySpan<byte> extensions, out ushort group)
    {
        group = 0;
        if (!TryExtension(extensions, ExtensionType.KeyShare, out ReadOnlySpan<byte> body) || body.Length != 2)
        {
            return false;
        }

        group = (ushort)((body[0] << 8) | body[1]);
        return true;
    }

    internal static string[]? ReadCertificateAuthorities(ReadOnlySpan<byte> extensions)
    {
        if (!TryExtension(extensions, ExtensionType.CertificateAuthorities, out ReadOnlySpan<byte> body))
        {
            return null;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> list) || reader.Remaining != 0)
        {
            return null;
        }

        int count = 0;
        TlsReader counter = new(list);
        while (counter.Remaining > 0)
        {
            if (!counter.TryReadVector16(out ReadOnlySpan<byte> distinguishedName) || distinguishedName.IsEmpty)
            {
                return null;
            }

            count++;
        }

        var names = new string[count];
        int index = 0;
        TlsReader items = new(list);
        while (items.Remaining > 0)
        {
            if (!items.TryReadVector16(out ReadOnlySpan<byte> distinguishedName))
            {
                return null;
            }

            try
            {
                names[index] = new X500DistinguishedName(distinguishedName.ToArray()).Name;
            }
            catch (CryptographicException)
            {
                return null;
            }

            index++;
        }

        return names;
    }

    private static bool TryExtension(ReadOnlySpan<byte> extensions, ushort wanted, out ReadOnlySpan<byte> body)
    {
        body = default;
        TlsReader reader = new(extensions);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadUInt16(out ushort type) || !reader.TryReadVector16(out ReadOnlySpan<byte> value))
            {
                return false;
            }

            if (type == wanted)
            {
                body = value;
                return true;
            }
        }

        return false;
    }

    private byte[] Message(HandshakeType type, int bodyLength)
    {
        EnsureBuffers();
        var message = new byte[4 + bodyLength];
        message[0] = (byte)type;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[1] = (byte)(bodyLength >> 16);
        message[2] = (byte)(bodyLength >> 8);
        message[3] = (byte)bodyLength;
        _body.AsSpan(0, bodyLength).CopyTo(message.AsSpan(4));
        return message;
    }

    private static void WritePlaintextHandshake(TlsOutput output, ReadOnlySpan<byte> handshake)
    {
        var record = new byte[5 + handshake.Length];
        record[0] = 22;
        record[1] = 3;
        record[2] = 1;
        record[3] = (byte)(handshake.Length >> 8);
        record[4] = (byte)handshake.Length;
        handshake.CopyTo(record.AsSpan(5));
        output.AddBytes(record);
    }

    private bool WriteOffered(ref TlsWriter writer, ushort type, ReadOnlySpan<byte> body)
    {
        if (_offeredCount == _offered.Length)
        {
            throw new InvalidOperationException("The ClientHello offers more extensions than the engine records.");
        }

        if (!WriteExtension(ref writer, type, body))
        {
            return false;
        }

        _offered[_offeredCount++] = type;
        return true;
    }

    private static bool WriteExtension(ref TlsWriter writer, ushort type, ReadOnlySpan<byte> body)
    {
        return writer.TryWriteUInt16(type) && writer.TryWriteVector16(body);
    }

    private bool WriteAlpn(ref TlsWriter writer, string[] protocols)
    {
        int list = 0;
        foreach (string protocol in protocols)
        {
            list += 1 + System.Text.Encoding.ASCII.GetByteCount(protocol);
        }

        var body = new byte[2 + list];
        body[0] = (byte)(list >> 8);
        body[1] = (byte)list;
        int at = 2;
        foreach (string protocol in protocols)
        {
            byte[] name = System.Text.Encoding.ASCII.GetBytes(protocol);
            body[at++] = (byte)name.Length;
            name.CopyTo(body.AsSpan(at));
            at += name.Length;
        }

        return WriteOffered(ref writer, ExtensionType.ApplicationLayerProtocolNegotiation, body);
    }

    private bool WriteServerName(ref TlsWriter writer, string name)
    {
        byte[] ascii = System.Text.Encoding.ASCII.GetBytes(name);
        var body = new byte[2 + 1 + 2 + ascii.Length];
        int list = 1 + 2 + ascii.Length;
        body[0] = (byte)(list >> 8);
        body[1] = (byte)list;
        body[3] = (byte)(ascii.Length >> 8);
        body[4] = (byte)ascii.Length;
        ascii.CopyTo(body.AsSpan(5));
        return WriteOffered(ref writer, ExtensionType.ServerName, body);
    }

    private uint ObfuscatedAge()
    {
        long milliseconds = Math.Max(0, Now() - _ticketIssued) * 1000L;
        return (uint)(milliseconds + _ticketAgeAdd);
    }

    private long Now()
    {
        return UnixTimeSeconds > 0 ? UnixTimeSeconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }
}
