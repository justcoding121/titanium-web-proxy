using System;
using System.Buffers;
using System.Net.Security;
using System.Threading;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

internal sealed partial class TlsEngine
{
    private const byte AlertHandshakeFailure = 40;
    private const byte AlertProtocolVersion = 70;
    private const byte AlertInternalError = 80;
    private const byte AlertNoApplicationProtocol = 120;
    private const int DefaultTicketLifetime = 6 * 60 * 60;
    private const int MaxTicketLifetime = 7 * 24 * 60 * 60;

    private static readonly ushort[] DefaultCiphers = [0x1301, 0x1303, 0x1302];
    private static readonly NamedGroup[] DefaultGroups =
    [
        NamedGroup.X25519MlKem768,
        NamedGroup.X25519,
        NamedGroup.Secp256r1,
        NamedGroup.Secp384r1,
    ];

    private static ReadOnlySpan<byte> HelloRetryRandom =>
    [
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    ];

    private TlsServerSelection? _selection;
    private TlsClientHelloInfo? _clientHelloInfo;
    private byte[]? _firstHello;
    private ClientHelloLayout _firstHelloLayout;
    private byte[]? _sessionId;
    private ushort _requestedGroup;

    /// <summary>
    ///     The named group this server settled on for key exchange, or 0 before the ClientHello is
    ///     accepted. Exposed so a test can assert which group won without parsing the ServerHello.
    /// </summary>
    internal NamedGroup NegotiatedGroup { get; private set; }
    private bool _resumed;
    private TlsResumptionOutcome _resumptionOutcome;

    internal bool AcceptedResumption => _resumed;

    /// <summary>
    /// Why the resumption attempt ended the way it did, or <see cref="TlsResumptionOutcome.None"/> before a
    /// ticket was considered. One enum write on a path that already unprotected a ticket or compared a
    /// binder, so a diagnostic hook can tell "the client offered no ticket" from "the ticket was refused".
    /// </summary>
    internal TlsResumptionOutcome ResumptionOutcome => _resumptionOutcome;

    /// <summary>
    ///     How many <c>NewSessionTicket</c> messages this server sent. A test reads it to prove that a resumed handshake
    ///     with a long-lived ticket does not re-issue one, and that a full handshake or a nearly-expired ticket does.
    /// </summary>
    internal int IssuedTicketCount => _issuedTicketCount;

    private int _issuedTicketCount;

    /// <summary>
    /// True when this ClientHello offered <c>psk_key_exchange_modes</c> including <c>psk_dhe_ke</c>. A ticket
    /// is only usable by a client that can present it on a later handshake, so a server that never saw the
    /// extension issues none (RFC 8446 section 4.6.1).
    /// </summary>
    private bool _clientOffersPskDheKe;
    private TlsCertificateCheck? _clientCheck;

    internal SslPolicyErrors ClientCertificateErrors => _clientCheck?.Errors ?? SslPolicyErrors.None;

    internal X509Chain? ClientChain => _clientCheck?.Chain;

    internal void ReleaseClientCheck()
    {
        _clientCheck?.Dispose();
        _clientCheck = null;
    }

    private string? _selectedAlpn;
    private SecretBuffer? _clientApplication;
    private SecretBuffer? _serverApplication;

    internal TlsClientHelloInfo? ClientHello => _clientHelloInfo;

    internal string? SelectedApplicationProtocol => _selectedAlpn;

    internal bool IsResumption => _resumed;

    internal void Resume(Func<TlsClientHelloInfo, TlsServerSelection> callback, TlsOutput output)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentNullException.ThrowIfNull(output);
        if (!_paused || _clientHelloInfo is null)
        {
            throw new InvalidOperationException("The engine is not waiting for a decision.");
        }

        try
        {
            _selection = callback(_clientHelloInfo);
        }
        catch (Exception)
        {
            output.Clear();
            Fail(output, AlertInternalError);
            return;
        }

        Resume(true, output);
    }

    private void HandleServer(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (_tls12Handshake && type != HandshakeType.ClientHello)
        {
            HandleTls12Server(type, bodyLength, output);
            return;
        }

        if (type == HandshakeType.ClientHello)
        {
            OnClientHello(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.Certificate)
        {
            OnClientCertificate(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.CertificateVerify)
        {
            OnClientCertificateVerify(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.Finished)
        {
            OnClientFinished(bodyLength, output);
            // Stryker disable once statement: the following handshake type does not match
            return;
        }

        if (type == HandshakeType.EndOfEarlyData)
        {
            OnEndOfEarlyData(bodyLength, output);
            return;
        }

        if (type == HandshakeType.KeyUpdate)
        {
            OnKeyUpdate(bodyLength, output);
        }
    }

    private void OnEndOfEarlyData(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.EndOfEarlyData, bodyLength);
        if (!HandshakeMessages.TryReadEndOfEarlyData(message, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (!_acceptEarly)
        {
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return;
        }

        _transcript!.Append(message);
        _acceptEarly = false;
        _earlyRead?.Dispose();
        _earlyRead = null;
    }

    private void OnClientHello(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.ClientHello, bodyLength);
        if (!HandshakeMessages.TryReadClientHello(message, out ClientHelloView hello, out ClientHelloLayout layout, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        _loggedRandom = hello.Random.ToArray();
        _clientOfferedEarly = TryExtension(hello.Extensions, ExtensionType.EarlyData, out _);
        // RFC 8446 section 4.6.1: a client that cannot present a ticket later offers no
        // psk_key_exchange_modes, so the server must not spend a NewSessionTicket on it. Recorded here,
        // before the retry branch, because a HelloRetryRequest keeps the extension the first hello sent.
        _clientOffersPskDheKe = OffersPskDheKe(hello.Extensions);
        if (_hrrSeen)
        {
            ContinueAfterRetry(message, hello, output);
            if (State != TlsEngineState.Closed)
            {
                _endOfRecord = true;
            }

            return;
        }

        _clientOfferedProtocols = DescribeOfferedProtocols(hello);
        if (DatagramTransport)
        {
            if (!OffersVersion(hello.Extensions, 0x0304))
            {
                Fail(output, AlertProtocolVersion);
                return;
            }
        }
        else if (OffersTls13 && OffersVersion(hello.Extensions, 0x0304))
        {
            _negotiatedVersion = 0x0304;
        }
        else if (OffersTls12 && ClientHelloOffersTls12(hello))
        {
            _tls12Handshake = true;
            _negotiatedVersion = 0x0303;
        }
        else
        {
            Fail(output, AlertProtocolVersion);
            return;
        }

        if (!OffersCompressionNull(hello.CompressionMethods))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        _firstHello = message;
        _firstHelloLayout = layout;
        _sessionId = hello.SessionId.ToArray();
        if (TryExtension(hello.Extensions, ExtensionType.QuicTransportParameters, out ReadOnlySpan<byte> transportParameters))
        {
            PeerTransportParameters = transportParameters.ToArray();
        }
        else if (DatagramTransport)
        {
            Fail(output, AlertMissingExtension);
            return;
        }

        _clientHelloInfo = new TlsClientHelloInfo(ReadServerName(hello.Extensions), message);
        State = TlsEngineState.WaitClientHelloDecision;
        _paused = true;
        _endOfRecord = true;
        output.AddEvent(TlsEventKind.ClientHelloReceived);
    }

    private void SendServerFlight(TlsOutput output)
    {
        if (_selection is null || _firstHello is null || _sessionId is null)
        {
            Fail(output, AlertInternalError);
            return;
        }

        // The hello was parsed and validated when it arrived, so the accepted message is re-sliced from its
        // recorded layout instead of parsed a second time.
        if (!HandshakeMessages.TryFromLayout(_firstHello, _firstHelloLayout, out ClientHelloView hello))
        {
            Fail(output, AlertInternalError);
            return;
        }

        if (_tls12Handshake)
        {
            SendTls12ServerFlight(hello, output);
            return;
        }

        _negotiatedVersion = 0x0304;
        if (!RequireGroups(hello.Extensions, output))
        {
            return;
        }

        if (!TrySelectCipher(hello.CipherSuites, out ushort cipher, out HashAlgorithmName hash, out TlsAeadSuite aead, out int keyLength))
        {
            Fail(output, AlertHandshakeFailure);
            return;
        }

        _selectedCipher = cipher;
        _transcript = new TranscriptStore(hash);
        _schedule = new TlsKeySchedule(hash);
        if (!TrySelectShare(hello, out ushort group, out byte[]? share))
        {
            Fail(output, AlertHandshakeFailure);
            return;
        }

        if (!TrySelectAlpn(hello.Extensions, out byte alpnAlert))
        {
            Fail(output, alpnAlert);
            return;
        }

        if (share is null)
        {
            if (_clientOfferedEarly)
            {
                _ignoreEarlyData = true;
            }

            _transcript.Append(_firstHello);
            SendHelloRetry(group, output);
            return;
        }

        if (!TryAcceptTicket(hello, _firstHello, out byte pskAlert, out bool transcriptAppended))
        {
            if (pskAlert != 0)
            {
                Fail(output, pskAlert);
                return;
            }
        }

        if (_schedule.Stage == KeyScheduleStage.None)
        {
            _schedule.InitializeEarly(ReadOnlySpan<byte>.Empty);
        }

        if (!transcriptAppended)
        {
            _transcript.Append(_firstHello);
        }

        EmitFlight(hello, group, share, hash, aead, keyLength, output);
    }

    private void ContinueAfterRetry(byte[] message, ClientHelloView hello, TlsOutput output)
    {
        if (_schedule is null || _transcript is null || _selection is null || _firstHello is null)
        {
            Fail(output, AlertInternalError);
            return;
        }

        if (!OffersVersion(hello.Extensions, 0x0304))
        {
            Fail(output, AlertProtocolVersion);
            return;
        }

        if (!OffersCompressionNull(hello.CompressionMethods))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (!HandshakeMessages.TryFromLayout(_firstHello, _firstHelloLayout, out ClientHelloView first) || !RetryHelloMatches(first, hello))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (!RequireGroups(hello.Extensions, output))
        {
            return;
        }

        if (!TryKeyShare(hello.Extensions, _requestedGroup, out byte[]? share) || share is null)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        Suite(_selectedCipher, out HashAlgorithmName hash, out TlsAeadSuite aead, out int keyLength);
        if (!TryAcceptTicket(hello, message, out byte pskAlert, out bool transcriptAppended))
        {
            if (pskAlert != 0)
            {
                Fail(output, pskAlert);
                return;
            }
        }

        if (_schedule.Stage == KeyScheduleStage.None)
        {
            _schedule.InitializeEarly(ReadOnlySpan<byte>.Empty);
        }

        if (!transcriptAppended)
        {
            _transcript.Append(message);
        }

        EmitFlight(hello, _requestedGroup, share, hash, aead, keyLength, output);
    }

    private void SendHelloRetry(ushort group, TlsOutput output)
    {
        var random = new byte[32];
        HelloRetryRandom.CopyTo(random);
        byte[] message = ServerHelloMessage(random, _sessionId!, _selectedCipher, VersionExtension(), GroupOnly(group), psk: false);
        _transcript!.ReplaceWithMessageHash();
        _transcript.Append(message);
        EmitRecord(output, 0, message);
        _hrrSeen = true;
        _requestedGroup = group;
        State = TlsEngineState.WaitClientHello;
    }

    private void EmitFlight(ClientHelloView hello, ushort group, byte[] clientShare, HashAlgorithmName hash, TlsAeadSuite aead, int keyLength, TlsOutput output)
    {
        NegotiatedGroup = (NamedGroup)group;
        bool acceptEarly = DecideEarlyData();
        Span<byte> serverShare = stackalloc byte[1216];
        Span<byte> secret = stackalloc byte[64];
        if (!TryAgree(group, clientShare, serverShare, secret, out int serverWritten, out int secretWritten))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        var random = new byte[32];
        _entropy.Fill(random);
        byte[] serverHello = ServerHelloMessage(random, _sessionId!, _selectedCipher, VersionExtension(), KeyShareEntry(group, serverShare[..serverWritten]), _resumed);
        _transcript!.Append(serverHello);
        int hashLength = TlsHkdf.HashLength(hash);
        Span<byte> transcriptHash = stackalloc byte[48];
        _transcript.CurrentHash(transcriptHash);
        _schedule!.AdvanceToHandshake(secret[..secretWritten]);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(secret[..secretWritten]);
        InstallServerHandshakeKeys(hash, aead, keyLength, hashLength, transcriptHash);

        // One pooled slab carries the whole flight, so a handshake with a certificate chain costs one
        // ArrayPool rent rather than one growing list plus one array per message. It is released in the
        // finally below, which also covers the alert paths that return early.
        var flight = new PooledBufferWriter();
        try
        {
            int at = flight.WrittenCount;
            WriteEncryptedExtensions(flight, _selectedAlpn, DatagramTransport ? LocalTransportParameters : null, acceptEarly);
            _transcript.Append(flight.WrittenSpan[at..]);
            if (!_resumed && _selection!.RequestClientCertificate)
            {
                at = flight.WrittenCount;
                flight.Write(CertificateRequestMessage);
                _transcript.Append(flight.WrittenSpan[at..]);
                _certificateRequested = true;
            }

            if (!_resumed)
            {
                at = flight.WrittenCount;
                flight.Write(CertificateMessage(_selection!.Certificate));
                _transcript.Append(flight.WrittenSpan[at..]);
                _transcript.CurrentHash(transcriptHash);
                if (!TrySign(hello, _selection.Certificate, hash, transcriptHash, out ushort scheme, out byte[] signature, out byte signAlert))
                {
                    Fail(output, signAlert);
                    return;
                }

                at = flight.WrittenCount;
                WriteCertificateVerify(flight, scheme, signature);
                _transcript.Append(flight.WrittenSpan[at..]);
            }

            _transcript.CurrentHash(transcriptHash);
            Span<byte> finishedKey = stackalloc byte[48];
            Span<byte> verifyData = stackalloc byte[48];
            TlsKeySchedule.FinishedKey(hash, _serverHandshakeSecret!.Span, finishedKey[..hashLength]);
            Mac(hash, finishedKey[..hashLength], transcriptHash[..hashLength], verifyData[..hashLength]);
            // Stryker disable once statement: the temporary is not read after the bytes are copied
            CryptographicOperations.ZeroMemory(finishedKey);
            at = flight.WrittenCount;
            WriteFinished(flight, verifyData[..hashLength]);
            _transcript.Append(flight.WrittenSpan[at..]);
            _transcript.CurrentHash(transcriptHash);
            _schedule.AdvanceToMaster();
            _clientApplication = new SecretBuffer(hashLength);
            _serverApplication = new SecretBuffer(hashLength);
            _exporter?.Dispose();
            _exporter = new SecretBuffer(hashLength);
            _schedule.ApplicationTrafficSecret(true, transcriptHash[..hashLength], _clientApplication.Span);
            _schedule.ApplicationTrafficSecret(false, transcriptHash[..hashLength], _serverApplication.Span);
            _schedule.ExporterMaster(transcriptHash[..hashLength], _exporter.Span);
            EmitRecord(output, 0, serverHello);
            if (_sessionId!.Length > 0)
            {
                output.AddBytes(ChangeCipherSpecRecord);
            }

            EmitRecord(output, 2, flight.WrittenSpan);
            _alertsEncrypted = true;
            State = _certificateRequested ? TlsEngineState.WaitClientCertificate : TlsEngineState.WaitFinished;
        }
        finally
        {
            flight.Release();
        }
    }

    private void OnClientCertificate(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.Certificate, bodyLength);
        if (!HandshakeMessages.TryReadCertificate(message, out CertificateView certificate, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (!certificate.RequestContext.IsEmpty)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (certificate.CertificateList.IsEmpty)
        {
            if (!MissingClientCertificateAllowed())
            {
                Fail(output, 116);
                return;
            }

            _transcript!.Append(message);
            State = TlsEngineState.WaitFinished;
            return;
        }

        TlsCertificateCheck check = TlsChainValidator.Evaluate(certificate.CertificateList, targetHost: null, _selection?.ClientTrustAnchors, serverCertificate: false, RevocationMode);
        if (!HasLeafCertificate(certificate.CertificateList))
        {
            check.Dispose();
            Fail(output, 42);
            return;
        }

        AdoptParsedLeaf(check);
        _transcript!.Append(message);
        if (_selection?.ClientCertificateCallback is not null)
        {
            _clientCheck = check;
            _paused = true;
            State = TlsEngineState.WaitClientCertificateDecision;
            output.AddEvent(TlsEventKind.ClientCertificateReceived);
            return;
        }

        if (check.Errors != SslPolicyErrors.None)
        {
            check.Dispose();
            Fail(output, 42);
            return;
        }

        check.Dispose();
        State = TlsEngineState.WaitClientCertificateVerify;
    }

    private bool MissingClientCertificateAllowed()
    {
        // SslStream asks the validation callback before treating a missing certificate as fatal.
        // Allow mode supplies a callback that accepts null; Require mode does not.
        RemoteCertificateValidationCallback? callback = _selection?.ClientCertificateCallback;
        if (callback is not null)
        {
            try
            {
                return callback(null!, null!, null, SslPolicyErrors.RemoteCertificateNotAvailable);
            }
            catch (Exception)
            {
                return false;
            }
        }

        return _selection?.RequireClientCertificate != true;
    }

    private void OnClientCertificateVerify(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.CertificateVerify, bodyLength);
        if (!HandshakeMessages.TryReadCertificateVerify(message, out ushort scheme, out ReadOnlySpan<byte> signature, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (_remoteCertificate is null || scheme is not (0x0403 or 0x0804))
        {
            Fail(output, 47);
            return;
        }

        HashAlgorithmName hash = HashOf(_selectedCipher);
        int hashLength = TlsHkdf.HashLength(hash);
        Span<byte> transcriptHash = stackalloc byte[48];
        _transcript!.CurrentHash(transcriptHash);
        Span<byte> content = stackalloc byte[64 + 34 + 48];
        content[..64].Fill(0x20);
        "TLS 1.3, client CertificateVerify"u8.CopyTo(content[64..]);
        content[64 + 33] = 0;
        transcriptHash[..hashLength].CopyTo(content[(64 + 34)..]);
        if (!TlsCertificateVerifier.Verify(_remoteCertificate, scheme, content[..(64 + 34 + hashLength)], signature))
        {
            Fail(output, AlertDecryptError);
            return;
        }

        _transcript.Append(message);
        _clientAuthenticated = true;
        State = TlsEngineState.WaitFinished;
    }

    private void OnClientFinished(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.Finished, bodyLength);
        if (!HandshakeMessages.TryReadFinished(message, out ReadOnlySpan<byte> verifyData, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        HashAlgorithmName hash = HashOf(_selectedCipher);
        int hashLength = TlsHkdf.HashLength(hash);
        Span<byte> transcriptHash = stackalloc byte[48];
        Span<byte> finishedKey = stackalloc byte[48];
        Span<byte> expected = stackalloc byte[48];
        _transcript!.CurrentHash(transcriptHash);
        TlsKeySchedule.FinishedKey(hash, _clientHandshakeSecret!.Span, finishedKey[..hashLength]);
        Mac(hash, finishedKey[..hashLength], transcriptHash[..hashLength], expected[..hashLength]);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(finishedKey);
        if (!CryptographicOperations.FixedTimeEquals(expected[..hashLength], verifyData))
        {
            Fail(output, AlertDecryptError);
            return;
        }

        _transcript.Append(message);
        _transcript.CurrentHash(transcriptHash);
        bool issueTicket = _selection?.Tickets is not null && _clientOffersPskDheKe && ShouldIssueTicket();
        if (issueTicket)
        {
            _resumptionMaster?.Dispose();
            _resumptionMaster = new SecretBuffer(hashLength);
            _schedule!.ResumptionMaster(transcriptHash[..hashLength], _resumptionMaster.Span);
        }

        InstallApplicationKeys();
        if (issueTicket)
        {
            SendTicket(hash, output);
        }
        State = TlsEngineState.Connected;
        _endOfRecord = true;
        output.AddEvent(TlsEventKind.HandshakeCompleted);
    }

    /// <summary>
    /// Whether this handshake must carry a fresh <c>NewSessionTicket</c>.
    /// <para>
    ///     A resumed handshake already holds a ticket the client can present again. Issuing another one costs a
    ///     resumption-PSK derivation, a ticket encryption and a post-handshake record, and it replaces on the client a
    ///     ticket that was still good for more than half its lifetime. Skipping it keeps the shorter resume path short
    ///     without ever leaving a client with a nearly-expired ticket: once the presented ticket is inside its last half
    ///     lifetime the re-issue always runs, which is also what re-anchors the client's ticket.
    /// </para>
    /// </summary>
    /// <returns>False only for a resume whose presented ticket still has more than half its lifetime left.</returns>
    private bool ShouldIssueTicket()
    {
        if (!_resumed)
        {
            return true;
        }

        long remaining = _ticketExpires - Now();
        return remaining <= _presentedTicketLifetime / 2;
    }

    private void InstallServerHandshakeKeys(HashAlgorithmName hash, TlsAeadSuite aead, int keyLength, int hashLength, ReadOnlySpan<byte> transcriptHash)
    {
        _clientHandshakeSecret?.Dispose();
        _serverHandshakeSecret?.Dispose();
        _clientHandshakeSecret = new SecretBuffer(hashLength);
        _serverHandshakeSecret = new SecretBuffer(hashLength);
        _schedule!.HandshakeTrafficSecret(true, transcriptHash[..hashLength], _clientHandshakeSecret.Span);
        _schedule.HandshakeTrafficSecret(false, transcriptHash[..hashLength], _serverHandshakeSecret.Span);
        if (DatagramTransport)
        {
            return;
        }

        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        TlsKeySchedule.DeriveTrafficKeys(hash, _clientHandshakeSecret.Span, key[..keyLength], iv);
        _read?.Dispose();
        _read = new TlsRecordProtector(aead, key[..keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        TlsKeySchedule.DeriveTrafficKeys(hash, _serverHandshakeSecret.Span, key[..keyLength], iv);
        _write?.Dispose();
        _write = new TlsRecordProtector(aead, key[..keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(key);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(iv);
    }

    private void InstallApplicationKeys()
    {
        if (DatagramTransport)
        {
            return;
        }

        HashAlgorithmName hash = HashOf(_selectedCipher);
        Suite(_selectedCipher, out _, out TlsAeadSuite aead, out int keyLength);
        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        TlsKeySchedule.DeriveTrafficKeys(hash, _clientApplication!.Span, key[..keyLength], iv);
        _read = InstallDirection(_read, aead, key[..keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        TlsKeySchedule.DeriveTrafficKeys(hash, _serverApplication!.Span, key[..keyLength], iv);
        _write = InstallDirection(_write, aead, key[..keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(key);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(iv);
    }

    /// <summary>
    ///     Points one direction at the application traffic key. The handshake protector was keyed for exactly
    ///     one flight of records, so it is rekeyed in place when it already carries this suite, and built only
    ///     when there is nothing to reuse.
    /// </summary>
    /// <param name="protector">The direction's current protector, or null when none was installed.</param>
    /// <param name="aead">The suite the application keys were derived for.</param>
    /// <param name="key">The application traffic key.</param>
    /// <param name="iv">The application traffic IV.</param>
    /// <param name="requireFips">True when the effective policy requires FIPS-approved platform crypto only.</param>
    /// <returns>The protector to use for the direction from now on.</returns>
    internal static TlsRecordProtector InstallDirection(TlsRecordProtector? protector, TlsAeadSuite aead, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, bool requireFips = false)
    {
        if (protector is null || protector.Suite != aead)
        {
            protector?.Dispose();
            return new TlsRecordProtector(aead, key, iv, requireFips);
        }

        protector.Rekey(key, iv);
        return protector;
    }

    private void EmitRecord(TlsOutput output, int level, ReadOnlySpan<byte> handshake)
    {
        if (DatagramTransport)
        {
            output.AddDatagram(level, handshake);
            return;
        }

        if (level == 0)
        {
            WriteServerRecord(output, handshake);
            return;
        }

        ProtectHandshake(output, handshake);
    }

    private void ProtectHandshake(TlsOutput output, ReadOnlySpan<byte> handshake)
    {
        if (DatagramTransport)
        {
            output.AddDatagram(State == TlsEngineState.Connected ? 3 : 2, handshake);
            return;
        }

        byte[] encrypted = ArrayPool<byte>.Shared.Rent(handshake.Length + 64);
        try
        {
            int written = _write!.Protect(22, handshake, encrypted);
            output.AddBytes(encrypted.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(encrypted);
        }
    }

    private bool TrySign(ClientHelloView hello, X509Certificate2 leaf, HashAlgorithmName transcriptHash, ReadOnlySpan<byte> hash, out ushort scheme, out byte[] signature, out byte alert)
    {
        scheme = 0;
        signature = [];
        alert = AlertHandshakeFailure;
        if (!TryOfferedSchemes(hello.Extensions, out ReadOnlySpan<byte> offered, out alert))
        {
            return false;
        }

        int hashLength = TlsHkdf.HashLength(transcriptHash);
        Span<byte> content = stackalloc byte[64 + 34 + 48];
        content[..64].Fill(0x20);
        "TLS 1.3, server CertificateVerify"u8.CopyTo(content[64..]);
        hash[..hashLength].CopyTo(content[(64 + 34)..]);
        ReadOnlySpan<byte> signedContent = content[..(64 + 34 + hashLength)];

        // One table probe resolves the curve scheme, the ECDSA signer and the RSA fallback for this leaf.
        // Asking each fact separately re-entered the same conditional weak table once per fact per handshake.
        CertificateKeys.CertificateKeySet keys = CertificateKeys.Lease(leaf);
        if (keys.Ecdsa.HasKey)
        {
            ushort ecdsaScheme = keys.Ecdsa.Scheme;
            if (ecdsaScheme is not (0x0403 or 0x0503) || !OfferedScheme(offered, ecdsaScheme) || !TlsAlgorithmSet.AllowsSignature(_algorithmPolicy, ecdsaScheme))
            {
                alert = AlertHandshakeFailure;
                return false;
            }

            ECDsa? signer = keys.Ecdsa.Lease();
            if (signer is null)
            {
                // The pool stayed saturated past its wait budget, so a lease was lost. A handshake that cannot sign
                // fails as one rather than surfacing a pool fault to the caller.
                alert = AlertHandshakeFailure;
                return false;
            }

            try
            {
                scheme = ecdsaScheme;
                signature = signer.SignData(signedContent, ecdsaScheme == 0x0403 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence);
                alert = 0;
                return true;
            }
            finally
            {
                keys.Ecdsa.Return(signer);
            }
        }

        if (!keys.Rsa.HasKey)
        {
            alert = AlertHandshakeFailure;
            return false;
        }

        RSA? rsa = keys.Rsa.Lease();
        if (rsa is null)
        {
            alert = AlertHandshakeFailure;
            return false;
        }

        try
        {
            if (rsa.KeySize < 2048 || !TlsAlgorithmSet.AllowsRsa(_algorithmPolicy, rsa.KeySize) || !OfferedScheme(offered, 0x0804))
            {
                alert = AlertHandshakeFailure;
                return false;
            }

            scheme = 0x0804;
            signature = rsa.SignData(signedContent, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            alert = 0;
            return true;
        }
        finally
        {
            keys.Rsa.Return(rsa);
        }
    }

    private bool TryAcceptTicket(ClientHelloView hello, byte[] message, out byte alert, out bool transcriptAppended)
    {
        alert = 0;
        transcriptAppended = false;
        _resumed = false;
        _resumptionOutcome = TlsResumptionOutcome.None;
        // A requested client certificate is not stored in the ticket. Resuming would skip CertificateRequest.
        if (_selection?.RequestClientCertificate == true)
        {
            _resumptionOutcome = TlsResumptionOutcome.ClientCertificateRequested;
            return false;
        }

        if (_selection?.Tickets is null)
        {
            _resumptionOutcome = TlsResumptionOutcome.NoTicketProtector;
            return false;
        }

        if (!TryExtension(hello.Extensions, ExtensionType.PreSharedKey, out ReadOnlySpan<byte> body))
        {
            _resumptionOutcome = TlsResumptionOutcome.NoPskExtension;
            return false;
        }

        // RFC 8446 section 4.2.9: pre_shared_key without psk_key_exchange_modes is missing_extension, and a
        // client that sends it cannot be resumed whatever its ticket says.
        if (!TryExtension(hello.Extensions, ExtensionType.PskKeyExchangeModes, out _))
        {
            _resumptionOutcome = TlsResumptionOutcome.NoDheKeyExchange;
            alert = AlertMissingExtension;
            return false;
        }

        if (!TryPskKeyExchange(hello.Extensions, out bool dhe, out alert))
        {
            // The extension is present but unreadable, so the mode list the client meant cannot be known.
            _resumptionOutcome = TlsResumptionOutcome.MalformedExtension;
            return false;
        }

        if (!dhe)
        {
            _resumptionOutcome = TlsResumptionOutcome.NoDheKeyExchange;
            return false;
        }

        if (!TryReadFirstTicket(body, out ReadOnlySpan<byte> identity, out ReadOnlySpan<byte> binder, out int binderTail, out alert))
        {
            _resumptionOutcome = TlsResumptionOutcome.MalformedExtension;
            return false;
        }

        Span<byte> plain = stackalloc byte[1024];
        try
        {
            if (!_selection.Tickets.TryUnprotect(identity, plain, out int plainLength) || !TryReadTicket(plain[..plainLength], out TicketView ticket))
            {
                _resumptionOutcome = TlsResumptionOutcome.TicketInvalid;
                return false;
            }

            HashAlgorithmName hash = HashOf(_selectedCipher);
            int hashLength = TlsHkdf.HashLength(hash);
            if (binder.Length != hashLength)
            {
                // A binder of the wrong length for the negotiated suite is a client bug, not a stale ticket.
                alert = AlertIllegalParameter;
                _resumptionOutcome = TlsResumptionOutcome.MalformedExtension;
                return false;
            }

            long now = Now();
            bool acceptable = ticket.Cipher == _selectedCipher &&
                ticket.Lifetime is > 0 and <= MaxTicketLifetime &&
                now <= ticket.Issued + ticket.Lifetime &&
                AsciiEquals(ticket.ServerName, _clientHelloInfo?.ServerName) &&
                AsciiEquals(ticket.Alpn, _selectedAlpn) &&
                ticket.LeafHash.SequenceEqual(CertificateKeys.LeafHash(_selection.Certificate));
            Span<byte> expected = stackalloc byte[48];
            Span<byte> transcriptHash = stackalloc byte[48];
            _transcript!.Append(message.AsSpan(0, message.Length - binderTail));
            _transcript.CurrentHash(transcriptHash);
            _transcript.Append(message.AsSpan(message.Length - binderTail));
            transcriptAppended = true;
            // The binder and the handshake share one early secret: deriving it here hands the main schedule its
            // Early stage directly, so a resumed handshake extracts the PSK once rather than twice.
            _schedule!.InitializeEarly(ticket.Psk);
            ReadOnlySpan<byte> empty = TlsHkdf.EmptyHash(hash);
            Span<byte> binderKey = stackalloc byte[48];
            Span<byte> finishedKey = stackalloc byte[48];
            _schedule.DeriveEarly("res binder"u8, empty, binderKey[..hashLength]);
            TlsKeySchedule.FinishedKey(hash, binderKey[..hashLength], finishedKey[..hashLength]);
            Mac(hash, finishedKey[..hashLength], transcriptHash[..hashLength], expected);
            // Stryker disable once statement: the temporary is not read after the bytes are copied
            CryptographicOperations.ZeroMemory(binderKey);
            // Stryker disable once statement: the temporary is not read after the bytes are copied
            CryptographicOperations.ZeroMemory(finishedKey);
            bool binderMatches = CryptographicOperations.FixedTimeEquals(expected[..hashLength], binder);
            if (!acceptable)
            {
                _schedule.AbandonPreSharedKey();
                _resumptionOutcome = TlsResumptionOutcome.MetadataMismatch;
                return false;
            }

            if (!binderMatches)
            {
                _schedule.AbandonPreSharedKey();
                alert = AlertDecryptError;
                _resumptionOutcome = TlsResumptionOutcome.BinderMismatch;
                return false;
            }

            _resumed = true;
            _resumptionOutcome = TlsResumptionOutcome.Resumed;
            _ticketMaxEarlyData = ticket.MaxEarlyData;
            _ticketExpires = ticket.Issued + ticket.Lifetime;
            _presentedTicketLifetime = ticket.Lifetime;
            _resumedIdentity = identity.ToArray();
            return true;
        }
        finally
        {
            // The unwrapped ticket holds the resumption PSK, whether or not this handshake resumes.
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private void SendTicket(HashAlgorithmName hash, TlsOutput output)
    {
        _issuedTicketCount++;
        var nonce = new byte[8];
        _entropy.Fill(nonce);
        var psk = new byte[TlsHkdf.HashLength(hash)];
        TlsKeySchedule.ResumptionPsk(hash, _resumptionMaster!.Span, nonce, psk);
        uint maxEarly = EnableEarlyData && EarlyDataReplay is not null && FingerprintProfile is null ? (uint)TlsEarlyData.MaxEarlyDataSize : 0;
        byte[] plain = WriteTicket(new TicketPlain
        {
            Cipher = _selectedCipher,
            Psk = psk,
            ServerName = _clientHelloInfo?.ServerName,
            Alpn = _selectedAlpn,
            Issued = Now(),
            Lifetime = DefaultTicketLifetime,
            LeafHash = CertificateKeys.LeafHash(_selection!.Certificate),
            MaxEarlyData = maxEarly,
        });
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(psk);
        byte[] identity = _selection.Tickets!.Protect(plain);
        // Stryker disable once statement: the temporary is not read after the bytes are copied
        CryptographicOperations.ZeroMemory(plain);
        var age = new byte[4];
        _entropy.Fill(age);
        byte[] message = NewSessionTicketMessage(DefaultTicketLifetime, age, nonce, identity, maxEarly);
        if (DatagramTransport)
        {
            output.AddDatagram(3, message);
            return;
        }
        ProtectHandshake(output, message);
    }

    // QUIC packet protection in this library is AES-128-GCM. A datagram server selects only TLS_AES_128_GCM_SHA256.
    private bool DatagramCipher(ushort cipher) => !DatagramTransport || cipher == 0x1301;

    private bool TrySelectCipher(ReadOnlySpan<byte> offered, out ushort cipher, out HashAlgorithmName hash, out TlsAeadSuite aead, out int keyLength)
    {
        cipher = 0;
        hash = default;
        aead = default;
        keyLength = 0;
        ushort[] supported = _selection!.CipherSuites ?? DefaultCiphers;
        if (_selection.PreferServerCipherOrder)
        {
            foreach (ushort candidate in supported)
            {
                if (ContainsCipher(offered, candidate) && DatagramCipher(candidate) && TlsAlgorithmSet.AllowsCipher(_algorithmPolicy, candidate) && Suite(candidate, out hash, out aead, out keyLength))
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
            if (Contains(supported, candidate) && DatagramCipher(candidate) && TlsAlgorithmSet.AllowsCipher(_algorithmPolicy, candidate) && Suite(candidate, out hash, out aead, out keyLength))
            {
                cipher = candidate;
                return true;
            }
        }

        return false;
    }

    private bool TrySelectShare(ClientHelloView hello, out ushort group, out byte[]? share)
    {
        group = 0;
        share = null;
        NamedGroup[] preference = _selection!.Groups ?? DefaultGroups;

        var shared = new System.Collections.Generic.List<NamedGroup>(preference.Length);
        var sharedBytes = new System.Collections.Generic.List<byte[]?>(preference.Length);
        foreach (NamedGroup candidate in preference)
        {
            if (!TlsAlgorithmSet.AllowsGroup(_algorithmPolicy, (ushort)candidate))
            {
                continue;
            }

            if (!TryKeyShare(hello.Extensions, (ushort)candidate, out byte[]? found) || found is null
                || !Advertised(hello.Extensions, (ushort)candidate))
            {
                continue;
            }

            shared.Add(candidate);
            sharedBytes.Add(found);
        }

        int? picked = SelectSharedGroup(shared);
        if (picked.HasValue)
        {
            group = (ushort)shared[picked.Value];
            share = sharedBytes[picked.Value];
            return true;
        }

        if (_hrrSeen)
        {
            return false;
        }

        foreach (NamedGroup candidate in preference)
        {
            if (!TlsAlgorithmSet.AllowsGroup(_algorithmPolicy, (ushort)candidate))
            {
                continue;
            }

            if (Advertised(hello.Extensions, (ushort)candidate))
            {
                group = (ushort)candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Picks the index of the group to use among those the client already shared, or null when it
    ///     shared none. Preference order decides, with one deliberate exception.
    ///     <para>
    ///         The NIST curves go through the platform provider: on Windows that is a CNG key import plus
    ///         a CNG agreement per handshake (measured near 1.5 ms for P-256), while pure X25519 is a
    ///         managed agreement at roughly 80 µs on every OS. So when the client shared both a NIST
    ///         point and an X25519 point, X25519 wins: the same classical security for a fraction of the
    ///         cost. A post-quantum hybrid keeps its place, because its security argument is not the
    ///         X25519 half.
    ///     </para>
    ///     <para>
    ///         A group the client did not share would cost a HelloRetryRequest round trip on top of the
    ///         agreement, which is why only shared groups are considered here.
    ///     </para>
    /// </summary>
    internal static int? SelectSharedGroup(System.Collections.Generic.IReadOnlyList<NamedGroup> shared)
    {
        if (shared.Count == 0)
        {
            return null;
        }

        if (shared[0] is not (NamedGroup.Secp256r1 or NamedGroup.Secp384r1))
        {
            return 0;
        }

        for (var i = 1; i < shared.Count; i++)
        {
            if (shared[i] == NamedGroup.X25519)
            {
                return i;
            }
        }

        return 0;
    }

    private bool TrySelectAlpn(ReadOnlySpan<byte> extensions, out byte alert)
    {
        alert = 0;
        _selectedAlpn = null;
        if (!TryExtension(extensions, ExtensionType.ApplicationLayerProtocolNegotiation, out ReadOnlySpan<byte> body))
        {
            return true;
        }

        string[]? ours = _selection!.ApplicationProtocols;
        if (!TryReadAlpn(body, out string[] theirs) || theirs.Length == 0)
        {
            alert = (byte)HandshakeAlert.DecodeError;
            return false;
        }

        if (ours is not null)
        {
            for (int i = 0; i < ours.Length; i++)
            {
                string protocol = ours[i];
                for (int j = 0; j < theirs.Length; j++)
                {
                    if (string.Equals(protocol, theirs[j], StringComparison.Ordinal))
                    {
                        _selectedAlpn = protocol;
                        return true;
                    }
                }
            }
        }

        if (_selection.RequireApplicationProtocol)
        {
            alert = AlertNoApplicationProtocol;
            return false;
        }

        return true;
    }

    private bool TryAgree(ushort group, ReadOnlySpan<byte> clientShare, Span<byte> serverShare, Span<byte> secret, out int serverWritten, out int secretWritten)
    {
        serverWritten = 0;
        secretWritten = 0;
        IKeyExchangeGroup exchange = KeyExchangeGroups.Create((NamedGroup)group);
        if (group == (ushort)NamedGroup.X25519MlKem768)
        {
            return exchange.TryEncapsulate(clientShare, _entropy, serverShare, secret, out serverWritten, out secretWritten);
        }

        using IPrivateKeyShare mine = exchange.GenerateKeyShare(_entropy);
        serverWritten = exchange.PublicKeyLength;
        mine.WritePublicKey(serverShare[..serverWritten]);
        return mine.TryComputeSharedSecret(clientShare, secret, out secretWritten);
    }

    private static bool Suite(ushort cipher, out HashAlgorithmName hash, out TlsAeadSuite aead, out int keyLength)
    {
        switch (cipher)
        {
            case 0x1301:
                hash = HashAlgorithmName.SHA256;
                aead = TlsAeadSuite.Aes128Gcm;
                keyLength = 16;
                return true;
            case 0x1302:
                hash = HashAlgorithmName.SHA384;
                aead = TlsAeadSuite.Aes256Gcm;
                keyLength = 32;
                return true;
            case 0x1303:
                hash = HashAlgorithmName.SHA256;
                aead = TlsAeadSuite.ChaCha20Poly1305;
                keyLength = 32;
                return true;
            default:
                hash = default;
                aead = default;
                keyLength = 0;
                return false;
        }
    }

    private static HashAlgorithmName HashOf(ushort cipher)
    {
        Suite(cipher, out HashAlgorithmName hash, out _, out _);
        return hash;
    }

    private static void Mac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (hash == HashAlgorithmName.SHA256)
        {
            HMACSHA256.HashData(key, data, destination);
            return;
        }

        HMACSHA384.HashData(key, data, destination);
    }

    private static bool OffersVersion(ReadOnlySpan<byte> extensions, ushort version)
    {
        if (!TryExtension(extensions, ExtensionType.SupportedVersions, out ReadOnlySpan<byte> body) || body.IsEmpty)
        {
            return false;
        }

        int length = body[0];
        if ((length & 1) != 0 || body.Length != 1 + length)
        {
            return false;
        }

        for (int i = 0; i < length; i += 2)
        {
            if (((body[1 + i] << 8) | body[2 + i]) == version)
            {
                return true;
            }
        }

        return false;
    }

    private static bool OffersCompressionNull(ReadOnlySpan<byte> methods)
    {
        return methods.Length == 1 && methods[0] == 0;
    }

    private bool RequireGroups(ReadOnlySpan<byte> extensions, TlsOutput output)
    {
        if (!TryExtension(extensions, ExtensionType.SupportedGroups, out ReadOnlySpan<byte> body))
        {
            Fail(output, AlertMissingExtension);
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> groups) || reader.Remaining != 0 || groups.Length == 0 || (groups.Length & 1) != 0)
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return false;
        }

        return true;
    }

    private static bool Advertised(ReadOnlySpan<byte> extensions, ushort group)
    {
        if (!TryExtension(extensions, ExtensionType.SupportedGroups, out ReadOnlySpan<byte> body))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> groups))
        {
            return false;
        }

        for (int i = 0; i + 1 < groups.Length; i += 2)
        {
            if (((groups[i] << 8) | groups[i + 1]) == group)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryKeyShare(ReadOnlySpan<byte> extensions, ushort group, out byte[]? share)
    {
        share = null;
        if (!TryExtension(extensions, ExtensionType.KeyShare, out ReadOnlySpan<byte> body))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> entries))
        {
            return false;
        }

        TlsReader entriesReader = new(entries);
        while (entriesReader.Remaining > 0)
        {
            if (!entriesReader.TryReadUInt16(out ushort found) || !entriesReader.TryReadVector16(out ReadOnlySpan<byte> key))
            {
                return false;
            }

            if (found == group)
            {
                share = key.ToArray();
                return true;
            }
        }

        return false;
    }

    private static string? ReadServerName(ReadOnlySpan<byte> extensions)
    {
        if (!TryExtension(extensions, ExtensionType.ServerName, out ReadOnlySpan<byte> body))
        {
            return null;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> list))
        {
            return null;
        }

        TlsReader names = new(list);
        if (!names.TryReadUInt8(out byte kind) || kind != 0 || !names.TryReadVector16(out ReadOnlySpan<byte> host))
        {
            return null;
        }

        return System.Text.Encoding.ASCII.GetString(host);
    }

    private static bool TryPskKeyExchange(ReadOnlySpan<byte> extensions, out bool dhe, out byte alert)
    {
        dhe = false;
        alert = 0;
        if (!TryExtension(extensions, ExtensionType.PskKeyExchangeModes, out ReadOnlySpan<byte> body))
        {
            alert = AlertMissingExtension;
            return false;
        }

        if (body.IsEmpty)
        {
            alert = (byte)HandshakeAlert.DecodeError;
            return false;
        }

        int count = body[0];
        if (body.Length != 1 + count)
        {
            alert = (byte)HandshakeAlert.DecodeError;
            return false;
        }

        dhe = PskModesIncludeDhe(body);
        return true;
    }

    /// <summary>
    /// True when the ClientHello carries a well-formed <c>psk_key_exchange_modes</c> naming
    /// <c>psk_dhe_ke</c>. A malformed extension answers false rather than failing the handshake here: a
    /// client that sent one is refusing a ticket, which is what the resumption path already reports.
    /// </summary>
    /// <param name="extensions">The ClientHello extension block.</param>
    /// <returns>True when the offer is present, well formed, and includes <c>psk_dhe_ke</c>.</returns>
    private static bool OffersPskDheKe(ReadOnlySpan<byte> extensions)
    {
        if (!TryExtension(extensions, ExtensionType.PskKeyExchangeModes, out ReadOnlySpan<byte> body)
            || body.IsEmpty
            || body.Length != 1 + body[0])
        {
            return false;
        }

        return PskModesIncludeDhe(body);
    }

    /// <summary>Scans a validated modes vector for <c>psk_dhe_ke</c> (1).</summary>
    /// <param name="body">The modes vector, whose first byte is the count.</param>
    /// <returns>True when the vector names <c>psk_dhe_ke</c>.</returns>
    private static bool PskModesIncludeDhe(ReadOnlySpan<byte> body)
    {
        int count = body[0];
        for (int i = 0; i < count; i++)
        {
            if (body[1 + i] == 1)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadFirstTicket(ReadOnlySpan<byte> body, out ReadOnlySpan<byte> identity, out ReadOnlySpan<byte> binder, out int binderTail, out byte alert)
    {
        identity = default;
        binder = default;
        binderTail = 0;
        alert = (byte)HandshakeAlert.DecodeError;
        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> identities) || !reader.TryReadVector16(out ReadOnlySpan<byte> binders) || reader.Remaining != 0)
        {
            return false;
        }

        if (!CountVectors(identities, 4, out int identityCount) || !CountBinders(binders, out int binderCount))
        {
            return false;
        }

        if (identityCount != binderCount || identityCount == 0)
        {
            alert = AlertIllegalParameter;
            return false;
        }

        TlsReader idReader = new(identities);
        if (!idReader.TryReadVector16(out identity) || identity.IsEmpty || !idReader.TryReadUInt32(out _))
        {
            return false;
        }

        TlsReader binderReader = new(binders);
        if (!binderReader.TryReadVector8(out binder) || binder.Length is not (32 or 48))
        {
            return false;
        }

        binderTail = 2 + binders.Length;
        alert = 0;
        return true;
    }

    private static bool CountBinders(ReadOnlySpan<byte> body, out int count)
    {
        count = 0;
        TlsReader reader = new(body);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadVector8(out ReadOnlySpan<byte> value) || value.IsEmpty)
            {
                return false;
            }

            count++;
        }

        return true;
    }

    private static bool CountVectors(ReadOnlySpan<byte> body, int trailing, out int count)
    {
        count = 0;
        TlsReader reader = new(body);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadVector16(out ReadOnlySpan<byte> value) || value.IsEmpty)
            {
                return false;
            }

            if (trailing > 0 && !reader.TryReadBytes(trailing, out _))
            {
                return false;
            }

            count++;
        }

        return true;
    }

    /// <summary>
    /// Validates the <c>signature_algorithms</c> extension of the accepted ClientHello and returns its raw
    /// <c>SignatureScheme</c> list. The list is two bytes per scheme and is scanned in place, so no array is
    /// allocated per handshake.
    /// </summary>
    private static bool TryOfferedSchemes(ReadOnlySpan<byte> extensions, out ReadOnlySpan<byte> list, out byte alert)
    {
        list = default;
        alert = AlertMissingExtension;
        if (!TryExtension(extensions, ExtensionType.SignatureAlgorithms, out ReadOnlySpan<byte> body))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out list) || reader.Remaining != 0 || (list.Length & 1) != 0 || list.Length == 0)
        {
            alert = (byte)HandshakeAlert.DecodeError;
            return false;
        }

        alert = 0;
        return true;
    }

    private static bool RetryHelloMatches(ClientHelloView first, ClientHelloView second)
    {
        if (first.LegacyVersion != second.LegacyVersion ||
            !first.Random.SequenceEqual(second.Random) ||
            !first.SessionId.SequenceEqual(second.SessionId) ||
            !first.CipherSuites.SequenceEqual(second.CipherSuites) ||
            !first.CompressionMethods.SequenceEqual(second.CompressionMethods))
        {
            return false;
        }

        return ExtensionsKept(first.Extensions, second.Extensions, fromFirst: true) &&
            ExtensionsKept(second.Extensions, first.Extensions, fromFirst: false);
    }

    private static bool ExtensionsKept(ReadOnlySpan<byte> source, ReadOnlySpan<byte> other, bool fromFirst)
    {
        TlsReader reader = new(source);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadUInt16(out ushort type) || !reader.TryReadVector16(out ReadOnlySpan<byte> body))
            {
                return false;
            }

            KeptExtension kept = ClassifyKept(type, body, other, fromFirst);
            if (kept == KeptExtension.Continue)
            {
                continue;
            }

            if (kept == KeptExtension.Reject)
            {
                return false;
            }

            if (!TryExtension(other, type, out ReadOnlySpan<byte> match) || !body.SequenceEqual(match))
            {
                return false;
            }
        }

        return true;
    }

    private enum KeptExtension
    {
        Continue,
        Reject,
        Compare,
    }

    private static KeptExtension ClassifyKept(ushort type, ReadOnlySpan<byte> body, ReadOnlySpan<byte> other, bool fromFirst)
    {
        if (type is ExtensionType.KeyShare or ExtensionType.Cookie or ExtensionType.Padding)
        {
            return KeptExtension.Continue;
        }

        if (type == ExtensionType.EarlyData)
        {
            if (fromFirst || TryExtension(other, type, out _))
            {
                return KeptExtension.Continue;
            }

            return KeptExtension.Reject;
        }

        if (type == ExtensionType.PreSharedKey)
        {
            if (!TryExtension(other, type, out ReadOnlySpan<byte> otherBody) || !SamePskIdentities(body, otherBody))
            {
                return KeptExtension.Reject;
            }

            return KeptExtension.Continue;
        }

        return KeptExtension.Compare;
    }

    internal static bool SamePskIdentities(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        // RFC 8446 section 4.1.2 lets the retry update obfuscated_ticket_age, so only the
        // identity list is compared; a valid second ClientHello may carry a newer age.
        TlsReader leftReader = new(left);
        TlsReader rightReader = new(right);
        if (!leftReader.TryReadVector16(out ReadOnlySpan<byte> leftIdentities)
            || !rightReader.TryReadVector16(out ReadOnlySpan<byte> rightIdentities))
        {
            return false;
        }

        TlsReader leftEntries = new(leftIdentities);
        TlsReader rightEntries = new(rightIdentities);
        while (leftEntries.Remaining > 0 || rightEntries.Remaining > 0)
        {
            if (!TryReadPskIdentity(ref leftEntries, out ReadOnlySpan<byte> leftIdentity)
                || !TryReadPskIdentity(ref rightEntries, out ReadOnlySpan<byte> rightIdentity)
                || !leftIdentity.SequenceEqual(rightIdentity))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadPskIdentity(ref TlsReader reader, out ReadOnlySpan<byte> identity)
    {
        if (!reader.TryReadVector16(out identity) || !reader.TryReadUInt32(out _))
        {
            identity = default;
            return false;
        }

        return true;
    }

    private static bool TryReadAlpn(ReadOnlySpan<byte> body, out string[] protocols)
    {
        protocols = [];
        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> list))
        {
            return false;
        }

        var found = new System.Collections.Generic.List<string>();
        TlsReader items = new(list);
        while (items.Remaining > 0)
        {
            if (!items.TryReadVector8(out ReadOnlySpan<byte> protocol) || protocol.IsEmpty)
            {
                return false;
            }

            found.Add(System.Text.Encoding.ASCII.GetString(protocol));
        }

        protocols = found.ToArray();
        return true;
    }

    private static bool ContainsCipher(ReadOnlySpan<byte> offered, ushort cipher)
    {
        for (int i = 0; i + 1 < offered.Length; i += 2)
        {
            if (((offered[i] << 8) | offered[i + 1]) == cipher)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the raw <c>signature_algorithms</c> list carries <paramref name="scheme"/>.</summary>
    private static bool OfferedScheme(ReadOnlySpan<byte> schemes, ushort scheme)
    {
        return ContainsCipher(schemes, scheme);
    }

    private static bool Contains(ReadOnlySpan<ushort> values, ushort wanted)
    {
        foreach (ushort value in values)
        {
            if (value == wanted)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Compares a ticket's stored server name or ALPN bytes with the value this handshake selected. Both are
    /// ASCII on the wire, so the comparison is over the raw bytes and allocates nothing.
    /// </summary>
    internal static bool AsciiEquals(ReadOnlySpan<byte> stored, string? current)
    {
        if (current is null)
        {
            return stored.IsEmpty;
        }

        int length = current.Length;
        if (stored.Length != length)
        {
            return false;
        }

        for (int i = 0; i < length; i++)
        {
            char c = current[i];
            if (c > 0x7F || stored[i] != (byte)c)
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] VersionExtension() => [0x03, 0x04];

    // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
    private static byte[] GroupOnly(ushort group) => [(byte)(group >> 8), (byte)group];

    private static byte[] KeyShareEntry(ushort group, ReadOnlySpan<byte> share)
    {
        var body = new byte[4 + share.Length];
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        body[0] = (byte)(group >> 8);
        body[1] = (byte)group;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        body[2] = (byte)(share.Length >> 8);
        body[3] = (byte)share.Length;
        share.CopyTo(body.AsSpan(4));
        return body;
    }

    private static byte[] ServerHelloMessage(byte[] random, byte[] session, ushort cipher, byte[] version, byte[] keyShare, bool psk)
    {
        var extensions = new System.Collections.Generic.List<byte>();
        AddExtension(extensions, ExtensionType.SupportedVersions, version);
        AddExtension(extensions, ExtensionType.KeyShare, keyShare);
        if (psk)
        {
            AddExtension(extensions, ExtensionType.PreSharedKey, [0, 0]);
        }

        var body = new System.Collections.Generic.List<byte> { 2, 0, 0, 0, 3, 3 };
        body.AddRange(random);
        body.Add((byte)session.Length);
        body.AddRange(session);
        body.Add((byte)(cipher >> 8));
        body.Add((byte)cipher);
        body.Add(0);
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        body.Add((byte)(extensions.Count >> 8));
        body.Add((byte)extensions.Count);
        body.AddRange(extensions);
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        body[1] = (byte)((body.Count - 4) >> 16);
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        body[2] = (byte)((body.Count - 4) >> 8);
        body[3] = (byte)(body.Count - 4);
        return body.ToArray();
    }

    private bool DecideEarlyData()
    {
        bool accept = _clientOfferedEarly
            && EnableEarlyData
            && EarlyDataReplay is not null
            && FingerprintProfile is null
            && _resumed
            && !_hrrSeen
            && _ticketMaxEarlyData > 0
            && _resumedIdentity is not null
            && EarlyDataReplay.TryAdmit(_resumedIdentity, Now(), _ticketExpires);
        if (accept)
        {
            InstallEarlyReadKeys();
            return true;
        }

        if (_clientOfferedEarly)
        {
            _ignoreEarlyData = true;
        }

        return false;
    }

    private void InstallEarlyReadKeys()
    {
        HashAlgorithmName hash = HashOf(_selectedCipher);
        int hashLength = TlsHkdf.HashLength(hash);
        Span<byte> transcriptHash = stackalloc byte[48];
        _transcript!.CurrentHash(transcriptHash);
        Span<byte> secret = stackalloc byte[48];
        _schedule!.DeriveEarly("c e traffic"u8, transcriptHash[..hashLength], secret[..hashLength]);
        _earlyTraffic?.Dispose();
        _earlyTraffic = new SecretBuffer(hashLength);
        secret[..hashLength].CopyTo(_earlyTraffic.Span);
        if (!DatagramTransport)
        {
            Suite(_selectedCipher, out _, out TlsAeadSuite aead, out int keyLength);
            Span<byte> key = stackalloc byte[32];
            Span<byte> iv = stackalloc byte[12];
            TlsKeySchedule.DeriveTrafficKeys(hash, secret[..hashLength], key[..keyLength], iv);
            _earlyRead?.Dispose();
            _earlyRead = new TlsRecordProtector(aead, key[..keyLength], iv, _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(iv);
        }

        CryptographicOperations.ZeroMemory(secret);
        _acceptEarly = true;
        _acceptedMaxEarlyData = _ticketMaxEarlyData;
        EarlyDataAccepted = true;
        EarlyDataLacksForwardSecrecy = true;
    }

    /// <summary>
    /// Writes the <c>EncryptedExtensions</c> message into the flight buffer. Extensions are written straight
    /// into the destination and the two length prefixes are patched afterwards, so the message costs no
    /// intermediate list or array.
    /// </summary>
    /// <param name="flight">The buffer the server flight is being assembled in.</param>
    /// <param name="alpn">The selected protocol, or null when none was agreed.</param>
    /// <param name="transportParameters">QUIC transport parameters, or null on TCP.</param>
    /// <param name="acceptEarly">True when this handshake accepted 0-RTT.</param>
    private static void WriteEncryptedExtensions(PooledBufferWriter flight, string? alpn, byte[]? transportParameters, bool acceptEarly)
    {
        int start = flight.WrittenCount;
        flight.Write([(byte)HandshakeType.EncryptedExtensions, 0, 0, 0, 0, 0]);
        if (alpn is not null)
        {
            WriteAlpnExtension(flight, System.Text.Encoding.ASCII.GetBytes(alpn));
        }

        if (transportParameters is not null)
        {
            WriteExtension(flight, ExtensionType.QuicTransportParameters, transportParameters);
        }

        if (acceptEarly)
        {
            WriteExtension(flight, ExtensionType.EarlyData, []);
        }

        WriteHandshakeLengths(flight, start, extensionLengthAt: 0);
    }

    private static void WriteCertificateVerify(PooledBufferWriter flight, ushort scheme, byte[] signature)
    {
        int start = flight.WrittenCount;
        Span<byte> header = stackalloc byte[8];
        header[0] = (byte)HandshakeType.CertificateVerify;
        header[4] = (byte)(scheme >> 8);
        header[5] = (byte)scheme;
        header[6] = (byte)(signature.Length >> 8);
        header[7] = (byte)signature.Length;
        flight.Write(header);
        flight.Write(signature);
        WriteHandshakeLengths(flight, start, extensionLengthAt: -1);
    }

    private static void WriteFinished(PooledBufferWriter flight, ReadOnlySpan<byte> verifyData)
    {
        int start = flight.WrittenCount;
        Span<byte> header = stackalloc byte[4];
        header[0] = (byte)HandshakeType.Finished;
        flight.Write(header);
        flight.Write(verifyData);
        WriteHandshakeLengths(flight, start, extensionLengthAt: -1);
    }

    /// <summary>
    /// Patches a handshake message's 24-bit body length, and the 16-bit extension length when the message
    /// carries one. Both are written after the body so neither needs a size computed up front.
    /// </summary>
    /// <param name="flight">The buffer holding the message.</param>
    /// <param name="start">The offset the message began at.</param>
    /// <param name="extensionLengthAt">The body offset of the 16-bit extension length, or -1 when there is none.</param>
    private static void WriteHandshakeLengths(PooledBufferWriter flight, int start, int extensionLengthAt)
    {
        int body = flight.WrittenCount - start - 4;
        Span<byte> message = flight.MutableWrittenSpan;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[start + 1] = (byte)(body >> 16);
        message[start + 2] = (byte)(body >> 8);
        message[start + 3] = (byte)body;
        if (extensionLengthAt < 0)
        {
            return;
        }

        int extensions = body - extensionLengthAt - 2;
        message[start + 4 + extensionLengthAt] = (byte)(extensions >> 8);
        message[start + 4 + extensionLengthAt + 1] = (byte)extensions;
    }

    private static void WriteExtension(PooledBufferWriter flight, ushort type, ReadOnlySpan<byte> body)
    {
        Span<byte> header = stackalloc byte[4];
        header[0] = (byte)(type >> 8);
        header[1] = (byte)type;
        header[2] = (byte)(body.Length >> 8);
        header[3] = (byte)body.Length;
        flight.Write(header);
        flight.Write(body);
    }

    /// <summary>Writes the ALPN extension, which carries a one-entry protocol list inside its body.</summary>
    /// <param name="flight">The buffer the flight is being assembled in.</param>
    /// <param name="name">The selected protocol name.</param>
    private static void WriteAlpnExtension(PooledBufferWriter flight, ReadOnlySpan<byte> name)
    {
        int listLength = 1 + name.Length;
        int bodyLength = 2 + listLength;
        Span<byte> header = stackalloc byte[7];
        header[0] = (byte)(ExtensionType.ApplicationLayerProtocolNegotiation >> 8);
        header[1] = (byte)ExtensionType.ApplicationLayerProtocolNegotiation;
        header[2] = (byte)(bodyLength >> 8);
        header[3] = (byte)bodyLength;
        header[4] = (byte)(listLength >> 8);
        header[5] = (byte)listLength;
        header[6] = (byte)name.Length;
        flight.Write(header);
        flight.Write(name);
    }

    private static ReadOnlySpan<byte> CertificateRequestMessage =>
    [
        13, 0, 0, 13,
        0,
        0, 10,
        0, 13, 0, 6, 0, 4, 4, 3, 8, 4,
    ];

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<X509Certificate2, byte[]> CertificateMessages = new();

    private static byte[] CertificateMessage(X509Certificate2 certificate) =>
        CertificateMessages.GetValue(certificate, static cert => EncodeCertificateMessage(cert.RawData));

    private static byte[] EncodeCertificateMessage(byte[] der)
    {
        var entry = new byte[3 + der.Length + 2];
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        entry[0] = (byte)(der.Length >> 16);
        entry[1] = (byte)(der.Length >> 8);
        entry[2] = (byte)der.Length;
        der.CopyTo(entry, 3);
        var message = new byte[8 + entry.Length];
        message[0] = 11;
        int body = 4 + entry.Length;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[1] = (byte)(body >> 16);
        message[2] = (byte)(body >> 8);
        message[3] = (byte)body;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[5] = (byte)(entry.Length >> 16);
        message[6] = (byte)(entry.Length >> 8);
        message[7] = (byte)entry.Length;
        entry.CopyTo(message, 8);
        return message;
    }

    private static byte[] CertificateVerifyMessage(ushort scheme, byte[] signature)
    {
        var message = new byte[8 + signature.Length];
        message[0] = 15;
        int body = 4 + signature.Length;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[2] = (byte)(body >> 8);
        message[3] = (byte)body;
        message[4] = (byte)(scheme >> 8);
        message[5] = (byte)scheme;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[6] = (byte)(signature.Length >> 8);
        message[7] = (byte)signature.Length;
        signature.CopyTo(message.AsSpan(8));
        return message;
    }

    private static byte[] NewSessionTicketMessage(uint lifetime, byte[] ageAdd, byte[] nonce, byte[] ticket, uint maxEarly)
    {
        int extensionBytes = maxEarly == 0 ? 0 : 8;
        int body = 4 + 4 + 1 + nonce.Length + 2 + ticket.Length + 2 + extensionBytes;
        var message = new byte[4 + body];
        message[0] = 4;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[1] = (byte)(body >> 16);
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[2] = (byte)(body >> 8);
        message[3] = (byte)body;
        WriteUint(message, 4, lifetime);
        ageAdd.CopyTo(message.AsSpan(8));
        message[12] = (byte)nonce.Length;
        nonce.CopyTo(message.AsSpan(13));
        int at = 13 + nonce.Length;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        message[at] = (byte)(ticket.Length >> 8);
        message[at + 1] = (byte)ticket.Length;
        ticket.CopyTo(message.AsSpan(at + 2));
        at += 2 + ticket.Length;
        message[at] = (byte)(extensionBytes >> 8);
        message[at + 1] = (byte)extensionBytes;
        if (maxEarly != 0)
        {
            message[at + 2] = 0;
            message[at + 3] = 42;
            message[at + 4] = 0;
            message[at + 5] = 4;
            WriteUint(message, at + 6, maxEarly);
        }

        return message;
    }

    /// <summary>The fields written into a ticket plaintext. Every field is read once, in order.</summary>
    private readonly ref struct TicketPlain
    {
        internal ushort Cipher { get; init; }

        internal ReadOnlySpan<byte> Psk { get; init; }

        internal string? ServerName { get; init; }

        internal string? Alpn { get; init; }

        internal long Issued { get; init; }

        internal uint Lifetime { get; init; }

        internal ReadOnlySpan<byte> LeafHash { get; init; }

        internal uint MaxEarlyData { get; init; }
    }

    private static byte[] WriteTicket(TicketPlain fields)
    {
        ushort cipher = fields.Cipher;
        ReadOnlySpan<byte> psk = fields.Psk;
        string? serverName = fields.ServerName;
        string? alpn = fields.Alpn;
        long issued = fields.Issued;
        uint lifetime = fields.Lifetime;
        ReadOnlySpan<byte> leafHash = fields.LeafHash;
        uint maxEarly = fields.MaxEarlyData;
        string name = serverName ?? string.Empty;
        string protocol = alpn ?? string.Empty;
        int nameLength = System.Text.Encoding.ASCII.GetByteCount(name);
        int protocolLength = System.Text.Encoding.ASCII.GetByteCount(protocol);
        var plain = new byte[2 + 1 + psk.Length + 2 + nameLength + 1 + protocolLength + 8 + 4 + 32 + (maxEarly == 0 ? 0 : 4)];
        int at = 0;
        plain[at++] = (byte)(cipher >> 8);
        plain[at++] = (byte)cipher;
        plain[at++] = (byte)psk.Length;
        psk.CopyTo(plain.AsSpan(at));
        at += psk.Length;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        plain[at++] = (byte)(nameLength >> 8);
        plain[at++] = (byte)nameLength;
        // The ticket carries the server name and the ALPN protocol as bytes, so they are encoded straight
        // into the buffer instead of through a temporary ASCII array per field.
        System.Text.Encoding.ASCII.GetBytes(name, plain.AsSpan(at));
        at += nameLength;
        plain[at++] = (byte)protocolLength;
        System.Text.Encoding.ASCII.GetBytes(protocol, plain.AsSpan(at));
        at += protocolLength;
        for (int i = 7; i >= 0; i--)
        {
            plain[at++] = (byte)(issued >> (8 * i));
        }

        WriteUint(plain, at, lifetime);
        at += 4;
        leafHash.CopyTo(plain.AsSpan(at));
        at += 32;
        if (maxEarly != 0)
        {
            WriteUint(plain, at, maxEarly);
        }

        return plain;
    }

    private static bool TryReadTicket(ReadOnlySpan<byte> plain, out TicketView ticket)
    {
        ticket = default;
        TlsReader reader = new(plain);
        if (!reader.TryReadUInt16(out ushort cipher) || !reader.TryReadVector8(out ReadOnlySpan<byte> psk) || psk.IsEmpty)
        {
            return false;
        }

        if (!reader.TryReadVector16(out ReadOnlySpan<byte> name) || !reader.TryReadVector8(out ReadOnlySpan<byte> alpn))
        {
            return false;
        }

        if (!reader.TryReadBytes(8, out ReadOnlySpan<byte> issuedBytes) || !reader.TryReadUInt32(out uint lifetime) || !reader.TryReadBytes(32, out ReadOnlySpan<byte> leaf))
        {
            return false;
        }

        uint maxEarly = 0;
        if (reader.Remaining == 4)
        {
            if (!reader.TryReadUInt32(out maxEarly))
            {
                return false;
            }
        }
        else if (reader.Remaining != 0)
        {
            return false;
        }

        long issued = 0;
        foreach (byte part in issuedBytes)
        {
            issued = (issued << 8) | part;
        }

        ticket = new TicketView
        {
            Cipher = cipher,
            Psk = psk,
            ServerName = name,
            Alpn = alpn,
            Issued = issued,
            Lifetime = lifetime,
            LeafHash = leaf,
            MaxEarlyData = maxEarly,
        };
        return true;
    }

    private static void WriteServerRecord(TlsOutput output, ReadOnlySpan<byte> handshake)
    {
        var record = new byte[5 + handshake.Length];
        record[0] = 22;
        record[1] = 3;
        record[2] = 3;
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        record[3] = (byte)(handshake.Length >> 8);
        record[4] = (byte)handshake.Length;
        handshake.CopyTo(record.AsSpan(5));
        output.AddBytes(record);
    }

    private static void AddExtension(System.Collections.Generic.List<byte> destination, ushort type, byte[] body)
    {
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        destination.Add((byte)(type >> 8));
        destination.Add((byte)type);
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        destination.Add((byte)(body.Length >> 8));
        destination.Add((byte)body.Length);
        destination.AddRange(body);
    }

    private static void WriteUint(byte[] destination, int at, uint value)
    {
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        destination[at] = (byte)(value >> 24);
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        destination[at + 1] = (byte)(value >> 16);
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        destination[at + 2] = (byte)(value >> 8);
        destination[at + 3] = (byte)value;
    }

    /// <summary>
    /// The fields of an unwrapped ticket, holding spans into the plaintext the caller decrypted. Nothing is
    /// copied out, so reading a ticket for one handshake allocates nothing.
    /// </summary>
    private readonly ref struct TicketView
    {
        internal ushort Cipher { get; init; }

        internal ReadOnlySpan<byte> Psk { get; init; }

        internal ReadOnlySpan<byte> ServerName { get; init; }

        internal ReadOnlySpan<byte> Alpn { get; init; }

        internal long Issued { get; init; }

        internal uint Lifetime { get; init; }

        internal ReadOnlySpan<byte> LeafHash { get; init; }

        internal uint MaxEarlyData { get; init; }
    }
}

internal static class CertificateKeys
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<X509Certificate2, CertificateKeySet> KeySets = new();

    internal enum EcdsaLeaseKind : byte
    {
        Shared = 0,
        Pooled = 1,
    }

    /// <summary>
    /// Windows imports a bounded signer pool, because an NCrypt handle cannot sign on two threads at once.
    /// The same is true of a macOS keychain item, which costs about 5.8 ms for P-256 and 18 ms for RSA 2048
    /// on every import, so both hosts import a bounded pool once and reuse it. Other hosts share the
    /// provider handle, which serializes safely there.
    /// </summary>
    internal static EcdsaLeaseKind ChooseEcdsaLease(bool windows, bool macOs) =>
        windows || macOs ? EcdsaLeaseKind.Pooled : EcdsaLeaseKind.Shared;

    /// <summary>
    /// How many imported signers one certificate keeps. Sized to the handshake concurrency the crypto policy
    /// admits rather than to the core count: a signature holds its handle for tens of microseconds, so a pool
    /// narrower than the handshakes that may run at once saturates on a burst and every queued handshake waits
    /// out a slice of the budget. A saturated pool is now waited on rather than worked around, so this number
    /// is what keeps the wait short instead of turning a burst into a queue of key imports.
    /// </summary>
    internal static int SignerSlots => SignerSlotsFor(Environment.ProcessorCount);

    /// <summary>
    /// Slots for a host of <paramref name="processorCount" /> cores: the handshake concurrency ceiling the
    /// crypto policy admits, capped so a very wide host does not import a key per admitted handshake.
    /// </summary>
    /// <param name="processorCount">The host's logical processor count.</param>
    /// <returns>Between four and thirty-two signer slots.</returns>
    internal static int SignerSlotsFor(int processorCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processorCount);
        int concurrency = CryptoExecutionPolicy.HandshakeConcurrencyLimit(processorCount);
        return SlotPool<ECDsa>.Normalize(Math.Min(32, Math.Max(4, concurrency)));
    }

    /// <summary>
    /// Resolves every cached signer fact for one leaf in a single table probe, so a handshake asks for the
    /// curve scheme, the ECDSA signer and the RSA fallback at one lookup rather than one probe each.
    /// </summary>
    /// <param name="certificate">The leaf being presented.</param>
    /// <returns>The leaf's cached signer facts.</returns>
    internal static CertificateKeySet Lease(X509Certificate2 certificate) =>
        KeySets.GetValue(certificate, static cert => new CertificateKeySet(cert));

    private static CertificateKeySet Resolve(X509Certificate2 certificate) => Lease(certificate);

    internal static bool HasEcdsa(X509Certificate2 certificate) => Resolve(certificate).Ecdsa.HasKey;

    internal static ushort EcdsaScheme(X509Certificate2 certificate) => Resolve(certificate).Ecdsa.Scheme;

    internal static ECDsa? BorrowEcdsa(X509Certificate2 certificate)
    {
        KeyLease<ECDsa> ecdsa = Resolve(certificate).Ecdsa;
        return ecdsa.HasKey ? ecdsa.Lease() : null;
    }

    internal static void ReturnEcdsa(X509Certificate2 certificate, ECDsa key) => Resolve(certificate).Ecdsa.Return(key);

    internal static RSA? Rsa(X509Certificate2 certificate) => Resolve(certificate).Rsa.Lease();

    internal static void ReturnRsa(X509Certificate2 certificate, RSA key) => Resolve(certificate).Rsa.Return(key);

    /// <summary>
    /// True when the certificate carries an RSA key this policy can sign with. The probe takes a lease for
    /// the length of one key-size read and returns it, so a certificate that will sign many handshakes pays
    /// no import for the check.
    /// </summary>
    /// <param name="certificate">The certificate to test.</param>
    /// <param name="policy">The algorithm policy the handshake runs under.</param>
    /// <returns>True when an RSA signature is available.</returns>
    internal static bool HasUsableRsaKey(X509Certificate2 certificate, TlsAlgorithmPolicy policy)
    {
        RSA? key = Rsa(certificate);
        if (key is null)
        {
            return false;
        }

        try
        {
            return key.KeySize >= 2048 && TlsAlgorithmSet.AllowsRsa(policy, key.KeySize);
        }
        finally
        {
            ReturnRsa(certificate, key);
        }
    }

    /// <summary>
    /// The SHA-256 digest of the certificate's DER encoding, which is what a session ticket stores to bind
    /// itself to one leaf. Hashed once per certificate rather than once per ticket, because
    /// <see cref="X509Certificate2.RawData"/> hands out a fresh copy of the encoding on every read. The
    /// returned array is the cache entry: callers read it and never write to it.
    /// </summary>
    internal static byte[] LeafHash(X509Certificate2 certificate) => Resolve(certificate).LeafHash;

    /// <summary>
    /// Every cached fact about one leaf's private keys, resolved once and kept for the certificate's life:
    /// the ECDSA signer lease with its curve scheme, the RSA fallback lease, and the DER digest a ticket binds
    /// itself to. A handshake reads all of it through one table probe.
    /// </summary>
    /// <remarks>
    /// A certificate private key is a provider handle, and one handle cannot sign on two threads.
    /// On macOS that handle is a keychain item (about 5.8 ms for P-256 and 18 ms for RSA 2048).
    /// On Windows it is an NCrypt key. An exportable key is imported into a bounded pool of signers
    /// and reused. A key that cannot be exported stays on its original handle. The curve scheme is read
    /// once here so a handshake never exports the key again.
    /// </remarks>
    internal sealed class CertificateKeySet
    {
        internal CertificateKeySet(X509Certificate2 certificate)
            : this(certificate, ChooseEcdsaLease(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()),
                poolRsa: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
        }

        /// <summary>
        ///     Resolves the set with the lease shapes a caller names. A host picks them from the platform, which is what
        ///     decides whether a private key may be exported and imported into a pool; a test names them so the pooled path
        ///     can be proved on a host that shares its provider handle.
        /// </summary>
        /// <param name="certificate">The leaf being presented.</param>
        /// <param name="ecdsaLease">Whether the ECDSA signer is imported into a pool or shared on its own handle.</param>
        /// <param name="poolRsa">Whether the RSA signer is imported into a pool or shared on its own handle.</param>
        internal CertificateKeySet(X509Certificate2 certificate, EcdsaLeaseKind ecdsaLease, bool poolRsa)
        {
            Ecdsa = CreateEcdsa(certificate, ecdsaLease);
            Rsa = CreateRsa(certificate, poolRsa);
            LeafHash = SHA256.HashData(certificate.RawData);
        }

        private static ushort SchemeOf(ECDsa key)
        {
            try
            {
                string? oid = key.ExportParameters(false).Curve.Oid.Value;
                return oid switch
                {
                    "1.2.840.10045.3.1.7" => 0x0403,
                    "1.3.132.0.34" => 0x0503,
                    "1.3.132.0.35" => 0x0603,
                    _ => (ushort)0,
                };
            }
            catch (CryptographicException)
            {
                return 0;
            }
        }

        /// <summary>The leaf's ECDSA signer lease, or a lease with no key when it presents an RSA key.</summary>
        internal KeyLease<ECDsa> Ecdsa { get; }

        /// <summary>The leaf's RSA signer lease, or a lease with no key when it presents an ECDSA key.</summary>
        internal KeyLease<RSA> Rsa { get; }

        /// <summary>The SHA-256 digest of the leaf's DER encoding, as the ticket cache entry.</summary>
        internal byte[] LeafHash { get; }

        private static KeyLease<ECDsa> CreateEcdsa(X509Certificate2 certificate, EcdsaLeaseKind leaseKind)
        {
            ECDsa? key = certificate.GetECDsaPrivateKey();
            if (key is null)
            {
                return KeyLease<ECDsa>.None;
            }

            ushort scheme = SchemeOf(key);
            if (leaseKind == EcdsaLeaseKind.Shared)
            {
                return KeyLease<ECDsa>.Shared(key, scheme);
            }

            return PoolEcdsa(key, scheme);
        }

        /// <summary>
        ///     Imports the key into a bounded pool of exported signers, falling back to the original handle when the key
        ///     cannot be exported. The key is disposed on the pooled path because the pool owns the copies from then on, and
        ///     kept on the fallback path because it becomes the shared signer.
        /// </summary>
        private static KeyLease<ECDsa> PoolEcdsa(ECDsa key, ushort scheme)
        {
            try
            {
                ECParameters parameters = key.ExportParameters(includePrivateParameters: true);
                key.Dispose();
                int slots = SignerSlots;
                return KeyLease<ECDsa>.Pooled(() => ECDsa.Create(parameters), slots, scheme);
            }
            catch (CryptographicException)
            {
                return KeyLease<ECDsa>.Shared(key, scheme);
            }
        }

        private static KeyLease<RSA> CreateRsa(X509Certificate2 certificate, bool poolRsa)
        {
            RSA? key = certificate.GetRSAPrivateKey();
            if (key is null)
            {
                return KeyLease<RSA>.None;
            }

            return poolRsa ? PoolRsa(key) : KeyLease<RSA>.Shared(key);
        }

        /// <summary>
        ///     Imports the RSA key into a bounded pool of exported signers. An RSA import is the expensive half of the pair on
        ///     both hosts: about 18 ms on a macOS keychain, and an NCrypt import on Windows. A ThreadLocal paid that on every
        ///     new thread-pool thread and never released the handle, so the pool is what a burst of handshakes shares instead.
        /// </summary>
        private static KeyLease<RSA> PoolRsa(RSA key)
        {
            try
            {
                RSAParameters parameters = key.ExportParameters(includePrivateParameters: true);
                key.Dispose();
                int slots = SignerSlots;
                return KeyLease<RSA>.Pooled(() => RSA.Create(parameters), slots, scheme: 0);
            }
            catch (CryptographicException)
            {
                return KeyLease<RSA>.Shared(key);
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The lease lives exactly as long as the certificate and is released by the slot pool; there is no owner to call Dispose.")]
    internal sealed class KeyLease<T> where T : class, IDisposable
    {
        private readonly T? _shared;
        private readonly SlotPool<T>? _pool;

        private KeyLease(T? shared, SlotPool<T>? pool, ushort scheme, bool hasKey)
        {
            _shared = shared;
            _pool = pool;
            Scheme = scheme;
            HasKey = hasKey;
        }

        internal ushort Scheme { get; }

        internal bool HasKey { get; }

        internal static KeyLease<T> None { get; } = new(null, null, 0, false);

        internal static KeyLease<T> Shared(T key, ushort scheme = 0) => new(key, null, scheme, true);

        internal static KeyLease<T> Pooled(Func<T> create, int slots, ushort scheme) =>
            new(null, new SlotPool<T>(create, slots), scheme, true);

        /// <summary>
        /// The signer to sign with, or <see langword="null" /> when there is none. A pool that stayed saturated past its
        /// wait budget has lost a lease, which is a failing handshake rather than an exception on the sign path.
        /// </summary>
        internal T? Lease()
        {
            if (_shared is not null)
            {
                return _shared;
            }

            if (_pool is null)
            {
                return null;
            }

            try
            {
                return _pool.Borrow();
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        internal void Return(T key) => _pool?.Return(key);
    }
}

/// <summary>
/// At most <c>slots</c> signers. One slot is leased to one caller at a time, because one NCrypt or
/// Keychain handle cannot sign on two threads. Idle slots are created on first use and then reused.
/// </summary>
/// <remarks>
///     A caller that finds every slot busy parks on a semaphore instead of spinning: a burst of handshakes
///     on a four-vCPU host would otherwise burn its whole CPU budget in a spin loop and starve the signature
///     it is waiting for. The wait is bounded by <see cref="SaturationWait" /> and never falls through to an
///     import of the caller's own: a fresh <c>RSA.Create</c> or <c>ECDsa.Create</c> from exported parameters
///     is a CNG key import on Windows (about 1 ms for RSA 2048) and the single largest cost a saturated
///     handshake can pay, while the slot a completing handshake returns costs a few microseconds to take.
///     The pool is sized to the handshake concurrency the crypto policy admits, so saturation is a burst
///     that drains rather than a steady state; a wait that runs out means a lease was lost, which is
///     reported as <see cref="TimeoutException" /> rather than absorbed by a key import.
/// </remarks>
internal sealed class SlotPool<T> : IDisposable where T : class, IDisposable
{
    /// <summary>
    /// How long a caller waits for a free slot before it reports a lost lease. Long enough that a burst
    /// drains (a signature holds its handle for tens of microseconds), short enough that a broken pool does
    /// not stall the handshake for the caller's whole budget. Settable so a test proves the wait path
    /// without waiting out the production budget.
    /// </summary>
    internal static TimeSpan DefaultSaturationWait => TimeSpan.FromSeconds(2);

    private readonly Func<T> _create;
    private readonly T?[] _slots;
    private readonly bool[] _held;
    private readonly int[] _free;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _available;
    private int _freeCount;
    private bool _disposed;

    internal SlotPool(Func<T> create, int slots)
    {
        ArgumentNullException.ThrowIfNull(create);
        _create = create;
        _slots = new T[Normalize(slots)];
        _held = new bool[_slots.Length];
        _free = new int[_slots.Length];
        for (var i = 0; i < _free.Length; i++)
        {
            _free[i] = i;
        }

        _freeCount = _free.Length;
        _available = new SemaphoreSlim(_free.Length, _free.Length);
    }

    internal static int Normalize(int slots) => slots < 1 ? 1 : slots;

    /// <summary>
    /// How long <see cref="Borrow"/> waits for a free slot before it reports a lost lease. Settable so a test
    /// can prove the wait path without waiting out the production budget.
    /// </summary>
    internal TimeSpan SaturationWait { get; set; } = DefaultSaturationWait;

    /// <summary>How many slots the pool holds, whether or not they have been created.</summary>
    internal int Capacity => _slots.Length;

    /// <summary>How many slots are idle right now. A test reads it to see a return land.</summary>
    internal int IdleCount
    {
        get
        {
            lock (_gate)
            {
                return _freeCount;
            }
        }
    }

    internal bool TryBorrow(out T? item)
    {
        item = null;
        if (Volatile.Read(ref _disposed) || !_available.Wait(0))
        {
            return false;
        }

        item = Take();
        return true;
    }

    /// <summary>
    /// Takes a signer, waiting for the slot another handshake holds. Never imports a signer of its own: every
    /// caller shares the pool's bounded set of already-imported handles.
    /// </summary>
    /// <returns>A signer the caller must give back with <see cref="Return" />.</returns>
    /// <exception cref="ObjectDisposedException">The pool was disposed before a slot became free.</exception>
    /// <exception cref="TimeoutException">
    ///     No slot became free within <see cref="SaturationWait" />, which means a lease was lost.
    /// </exception>
    internal T Borrow()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        if (!_available.Wait(SaturationWait))
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            throw new TimeoutException(
                $"No signer slot became free within {SaturationWait.TotalMilliseconds:F0} ms: the pool holds {_slots.Length} and a lease was not returned.");
        }

        // The pool may have been disposed while this caller was parked, which would hand out a signer that
        // Dispose already released.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        return Take();
    }

    internal void Return(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        bool released = false;
        bool pooled = false;
        lock (_gate)
        {
            for (var i = 0; i < _slots.Length; i++)
            {
                if (!ReferenceEquals(_slots[i], item))
                {
                    continue;
                }

                // A signer the pool still holds is never disposed here: a duplicate return is ignored, and
                // only a signer imported under saturation belongs to the caller.
                pooled = true;
                if (_held[i])
                {
                    _held[i] = false;
                    _free[_freeCount++] = i;
                    released = true;
                }

                break;
            }
        }

        if (released && !Volatile.Read(ref _disposed))
        {
            _available.Release();
            return;
        }

        if (!pooled)
        {
            item.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            for (var i = 0; i < _slots.Length; i++)
            {
                _slots[i]?.Dispose();
                _slots[i] = null;
            }

            _freeCount = 0;
        }

        _available.Dispose();
    }

    private T Take()
    {
        int index;
        lock (_gate)
        {
            index = _free[--_freeCount];
            _held[index] = true;
        }

        return Slot(index);
    }

    private T Slot(int index)
    {
        T? existing = _slots[index];
        if (existing is not null)
        {
            return existing;
        }

        T created = _create();
        T? prior = Interlocked.CompareExchange(ref _slots[index], created, null);
        if (prior is not null)
        {
            created.Dispose();
            return prior;
        }

        return created;
    }
}
