using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// Reject paths the handshake suites never take: a bad TLS 1.2 ServerKeyExchange signature,
/// a second CertificateStatus, a QUIC server that is offered only TLS 1.2, and codec bounds
/// that must close the connection instead of continuing.
/// </summary>
[TestClass]
public sealed class ProtocolInvariantGapTests
{
    [TestMethod]
    public void Tls12ClientRejectsIllegalServerHelloExtensions()
    {
        RejectsHello(0x0301, null, 47);
        RejectsHello(0x0303, Extension(ExtensionType.SupportedVersions, [0x03]), 50);
        RejectsHello(0x0303, Extension(ExtensionType.SupportedVersions, [0x03, 0x02]), 47);
        RejectsHello(0x0303, Extension(ExtensionType.ExtendedMasterSecret, [0x00]), 47);
        RejectsHello(0x0303, Extension(ExtensionType.RenegotiationInfo, [0x01, 0x01]), 47);
        RejectsHello(0x0303, Extension(ExtensionType.EcPointFormats, [0x01, 0x01]), 47);
        RejectsHello(0x0303, Extension(ExtensionType.MaxFragmentLength, [0x01]), 47);
    }

    [TestMethod]
    public void Tls12ClientRejectsAnAlpnProtocolItDidNotOffer()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            EnabledProtocols = SslProtocols.Tls12,
            ApplicationProtocols = ["h2"],
        };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] alpn = Extension(ExtensionType.ApplicationLayerProtocolNegotiation, [0x00, 0x03, 0x02, (byte)'h', (byte)'3']);
        AdvanceExpectingAlert(client, ServerHello(0xC02B, 0x0303, random: null, alpn), output, 47);
    }

    [TestMethod]
    public void Tls12ClientRejectsASecondCertificateStatusAndAnEarlyFinished()
    {
        using TlsEngine status = ReachKeyExchange();
        var output = new TlsOutput();
        status.Advance(Handshake(22, [0x01, 0x00, 0x00]), out _, output);
        Assert.AreEqual(TlsEngineState.WaitTls12ServerKeyExchange, status.State, "the first status was refused");
        AdvanceExpectingAlert(status, Handshake(22, [0x01, 0x00, 0x00]), output, 10);

        using TlsEngine early = ReachKeyExchange();
        AdvanceExpectingAlert(early, Handshake(20, new byte[12]), new TlsOutput(), 10);
    }

    [TestMethod]
    public void Tls12ClientRejectsAServerKeyExchangeWhoseSignatureDoesNotVerify()
    {
        using TlsEngine client = ReachKeyExchange();
        byte[] point = new byte[65];
        point[0] = 0x04;
        point.AsSpan(1).Fill(0x02);
        AdvanceExpectingAlert(client, KeyExchange(0x0017, point, new byte[64]), new TlsOutput(), 51);
    }

    [TestMethod]
    public void Tls12ClientRejectsAnEmptyCertificateRequestAndAPaddedServerHelloDone()
    {
        using (TlsEngine client = ReachSignedKeyExchange(out _))
        {
            Assert.AreEqual(TlsEngineState.WaitTls12ServerHelloDone, client.State);
            AdvanceExpectingAlert(client, Handshake(13, []), new TlsOutput(), 50);
        }

        using (TlsEngine client = ReachSignedKeyExchange(out _))
        {
            AdvanceExpectingAlert(client, Handshake(14, [0x00]), new TlsOutput(), 50);
        }
    }

    [TestMethod]
    public void Tls12ClientRejectsAMalformedNewSessionTicketAfterItsFinished()
    {
        using TlsEngine client = ReachSignedKeyExchange(out _);
        var output = new TlsOutput();
        client.Advance(Handshake(14, []), out _, output);
        Assert.AreEqual(TlsEngineState.WaitTls12ServerChangeCipherSpec, client.State, "ServerHelloDone did not complete the client flight");
        AdvanceExpectingAlert(client, Handshake(4, [0x00]), output, 50);
    }

    [TestMethod]
    public void QuicServerRejectsAClientThatCannotDoTls13OrOmitsTransportParameters()
    {
        using var tls12 = new TlsEngine(TlsRole.Client, serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        tls12.Advance([], out _, output);
        byte[] legacy = output.Bytes.ToArray();
        using var quicServer = new TlsEngine(TlsRole.Server) { DatagramTransport = true };
        quicServer.Advance(legacy, out _, output);
        Assert.AreEqual(TlsEngineState.Closed, quicServer.State);
        Assert.AreEqual(70, quicServer.LastLocalAlert);

        using var tls13 = new TlsEngine(TlsRole.Client, serverName: "localhost");
        output.Clear();
        tls13.Advance([], out _, output);
        using var missing = new TlsEngine(TlsRole.Server) { DatagramTransport = true };
        missing.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreEqual(TlsEngineState.Closed, missing.State);
        Assert.AreEqual(109, missing.LastLocalAlert);
    }

    [TestMethod]
    public void AnUnnegotiatedEngineReportsNoProtocolAndRefusesExporterMaterial()
    {
        using var engine = new TlsEngine(TlsRole.Client, serverName: "localhost");
        Assert.AreEqual(SslProtocols.None, engine.NegotiatedProtocol);
        Assert.ThrowsException<InvalidOperationException>(() => engine.ExportKeyingMaterial("EXPORTER-test", [], new byte[32]));

        using var stream = new TlsStream(new System.IO.MemoryStream());
        Assert.ThrowsException<NotSupportedException>(() => stream.Position = 1);
        Assert.ThrowsException<NotSupportedException>(() => _ = stream.Position);
        Assert.ThrowsException<NotSupportedException>(() => stream.Seek(0, System.IO.SeekOrigin.Begin));
        Assert.ThrowsException<NotSupportedException>(() => stream.SetLength(1));
        Assert.ThrowsException<NotSupportedException>(() => stream.NegotiateClientCertificateAsync().GetAwaiter().GetResult());
        var denied = Assert.ThrowsException<InvalidOperationException>(() => stream.Read(new byte[1], 0, 1));
        StringAssert.Contains(denied.Message, "authenticated");
    }

    [TestMethod]
    public void HandshakeCodecsRejectTruncatedAndOversizedMessages()
    {
        Assert.IsFalse(HandshakeFraming.TryReadHeader([1, 2, 3], out _, out _));
        Assert.IsFalse(HandshakeFraming.TrySplitMessage([1, 0, 0, 0, 1], out _, out _, out HandshakeAlert split));
        Assert.AreEqual(HandshakeAlert.DecodeError, split);
        byte[] huge = [1, 0x10, 0x00, 0x01];
        Assert.IsFalse(HandshakeFraming.TrySplitMessage(huge, out _, out _, out split));
        Assert.AreEqual(HandshakeAlert.DecodeError, split);
        Assert.IsFalse(HandshakeFraming.TrySplitMessage([1, 2, 3], out _, out _, out split), "a header shorter than four bytes is not a message");
        Assert.AreEqual(HandshakeAlert.DecodeError, split);

        Assert.IsFalse(HandshakeFraming.TryUnwrapHandshakeRecord([], out _, out bool incomplete, out HandshakeAlert recordAlert));
        Assert.IsFalse(incomplete);
        Assert.AreEqual(HandshakeAlert.DecodeError, recordAlert);
        Assert.IsFalse(HandshakeFraming.TryUnwrapHandshakeRecord([22, 3], out _, out incomplete, out recordAlert));
        Assert.IsTrue(incomplete);
        Assert.AreEqual(default, recordAlert);
        Assert.IsFalse(HandshakeFraming.TryUnwrapHandshakeRecord([23, 3, 3, 0, 1, 0], out _, out _, out recordAlert));
        Assert.AreEqual(HandshakeAlert.DecodeError, recordAlert);

        var reassembler = new HandshakeReassembler(8);
        Assert.IsFalse(reassembler.TryAppend(new byte[20], out HandshakeAlert append));
        Assert.AreEqual(HandshakeAlert.DecodeError, append);
        reassembler.Return();
        reassembler.Return();

        var growing = new HandshakeReassembler();
        Assert.IsTrue(growing.TryAppend(new byte[5000], out _));
        growing.Return();

        var declared = new HandshakeReassembler(4);
        Assert.IsFalse(declared.TryAppend([1, 0, 0, 5], out HandshakeAlert take), "a body longer than the cap must be rejected before any body byte arrives");
        Assert.AreEqual(HandshakeAlert.DecodeError, take);
        Assert.IsFalse(declared.TryTake(stackalloc byte[8], out _, out _, out _, out take), "the rejected header must not be delivered later");
        Assert.AreEqual(HandshakeAlert.DecodeError, take);

        var emptyAppend = new HandshakeReassembler();
        Assert.IsTrue(emptyAppend.TryAppend([], out HandshakeAlert emptyAlert));
        Assert.AreEqual(default, emptyAlert);

        var shortDestination = new HandshakeReassembler();
        Assert.IsTrue(shortDestination.TryAppend([1, 0, 0, 4, 1, 2, 3, 4], out _));
        try
        {
            shortDestination.TryTake(stackalloc byte[2], out _, out _, out _, out _);
            Assert.Fail("a short destination was accepted");
        }
        catch (TlsProtocolViolation)
        {
        }

        Span<byte> finished = stackalloc byte[8];
        Assert.IsFalse(HandshakeMessages.TryWriteFinishedV12(finished, new byte[12], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteFinishedV12(new byte[32], new byte[11], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteFinishedV12(new byte[3], new byte[12], out _), "twelve bytes of verify_data do not fit in a three-byte message");
        Assert.IsFalse(HandshakeMessages.TryReadClientKeyExchangeEcdhe(Message(HandshakeType.Finished, new byte[12]), out _, out HandshakeAlert wrongKey));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, wrongKey);
        Assert.IsFalse(HandshakeMessages.TryReadServerHelloDone(Message(HandshakeType.Finished, []), out HandshakeAlert wrongDone));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, wrongDone);
        Assert.IsFalse(HandshakeMessages.TryReadFinishedV12([1, 2, 3], out _, out HandshakeAlert shortFinished));
        Assert.AreEqual(HandshakeAlert.DecodeError, shortFinished);
        Assert.IsFalse(HandshakeMessages.TryReadEndOfEarlyData(Message(HandshakeType.Finished, []), out HandshakeAlert wrongEarly));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, wrongEarly);
        Assert.IsFalse(HandshakeMessages.TryReadEndOfEarlyData(Message(HandshakeType.EndOfEarlyData, [0x00]), out HandshakeAlert paddedEarly));
        Assert.AreEqual(HandshakeAlert.DecodeError, paddedEarly);
        Assert.IsFalse(HandshakeMessages.TryReadCompressedCertificate(Message(HandshakeType.Finished, []), out _, out _, out _, out HandshakeAlert wrongCompressed));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, wrongCompressed);
        Assert.IsFalse(HandshakeMessages.TryReadMessageHash([1, 2, 3], out _, out HandshakeAlert shortHash));
        Assert.AreEqual(HandshakeAlert.DecodeError, shortHash);
        Assert.IsFalse(HandshakeMessages.TryWriteServerHelloDone([], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteClientKeyExchangeEcdhe(new byte[2], [0x04], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteServerKeyExchangeEcdhe(new byte[2], 0x001D, [0x04], 0x0403, [1], out _));
        Assert.IsFalse(HandshakeMessages.TryReadFinishedV12(Message(HandshakeType.Finished, new byte[11]), out _, out HandshakeAlert finishedAlert));
        Assert.AreEqual(HandshakeAlert.DecodeError, finishedAlert);
        Assert.IsFalse(HandshakeMessages.TryReadServerHelloDone(Message(HandshakeType.ServerHelloDone, [0x00]), out HandshakeAlert doneAlert));
        Assert.AreEqual(HandshakeAlert.DecodeError, doneAlert);
    }

    [TestMethod]
    public void TlsWriterRejectsALengthPrefixThatIsNotATlsWidth()
    {
        TlsWriter writer = TlsWriter.Over(new byte[16]);
        try
        {
            writer.TryReserveLength(4, out _);
            Assert.Fail("a 4-byte length prefix was reserved");
        }
        catch (TlsProtocolViolation)
        {
        }

        try
        {
            writer.TryPatchLength(0, 4);
            Assert.Fail("a 4-byte length prefix was patched");
        }
        catch (TlsProtocolViolation)
        {
        }

        Assert.IsTrue(writer.TryWriteUInt8(1));
        try
        {
            writer.TryPatchLength(8, 1);
            Assert.Fail("a length prefix past the written bytes was patched");
        }
        catch (TlsProtocolViolation)
        {
        }

        TlsWriter narrow = TlsWriter.Over(new byte[3]);
        Assert.IsFalse(narrow.TryWriteUInt32(1));
        Assert.IsTrue(narrow.TryReserveLength(1, out int at));
        Assert.IsTrue(narrow.TryWriteUInt16(0x0102));
        Assert.IsTrue(narrow.TryPatchLength(at, 1));
        Assert.AreEqual(2, narrow.WrittenBytes[0]);

        TlsWriter empty = TlsWriter.Over(new byte[4]);
        Assert.IsTrue(empty.TryFlush(new ArrayBufferWriter()));
        Assert.IsTrue(empty.TryWriteUInt16(1));
        Assert.IsFalse(empty.TryFlush(new ShortBufferWriter()));
    }

    [TestMethod]
    public void RecordBoundsRejectAShortIvAHugeCiphertextAndABadChangeCipherSpec()
    {
        Assert.ThrowsException<ArgumentException>(() => new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, new byte[16], new byte[4]));
        Assert.ThrowsException<ArgumentException>(() => new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, new byte[32], new byte[12]));
        Assert.ThrowsException<ArgumentException>(() => TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, new byte[32], new byte[4]));

        using var aes = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, new byte[16], new byte[4]);
        Assert.ThrowsException<ArgumentException>(() => aes.Protect(23, [1, 2, 3], new byte[4]));
        byte[] declared = [23, 3, 3, 0, 40];
        Assert.AreEqual(TlsRecordAlert.UnexpectedMessage, aes.TryUnprotect(declared).Alert);

        using var chacha = TlsRecordProtector.CreateTls12(TlsAeadSuite.ChaCha20Poly1305, new byte[32], new byte[12]);
        Assert.ThrowsException<ArgumentException>(() => chacha.Protect(23, [1], new byte[4]));

        using var tls13 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, new byte[16], new byte[12]);
        Assert.ThrowsException<TlsRecordException>(() => tls13.Protect(23, [1], new byte[64], padding: -1));
        byte[] overflow = [23, 3, 3, 0x41, 0x01];
        Assert.AreEqual(TlsRecordAlert.RecordOverflow, tls13.TryUnprotect(overflow).Alert);
        byte[] handshake = [22, 3, 3, 0, 1, 0];
        Assert.AreEqual(TlsRecordAlert.UnexpectedMessage, tls13.TryUnprotect(handshake).Alert);
        tls13.Dispose();
        tls13.Dispose();

        Assert.IsFalse(TlsPlaintextRecord.TryReadHeader([22, 3], out _, out _, out _, out _));
        int accepted = 0;
        Assert.IsFalse(TlsPlaintextRecord.TryAcceptChangeCipherSpec([20, 3, 3, 0, 1, 0], ref accepted));
        Assert.IsTrue(TlsPlaintextRecord.TryAcceptChangeCipherSpec([20, 3, 3, 0, 1, 1], ref accepted));
        Assert.IsFalse(TlsPlaintextRecord.TryAcceptChangeCipherSpec([20, 3, 3, 0, 1, 1], ref accepted));
    }

    [TestMethod]
    public void KeyScheduleAndTranscriptRejectTheWrongLengths()
    {
        using var schedule = new TlsKeySchedule(HashAlgorithmName.SHA256);
        Assert.ThrowsException<ArgumentException>(() => schedule.InitializeEarly(new byte[16]));
        schedule.InitializeEarly([]);
        schedule.AdvanceToHandshake([]);
        Assert.ThrowsException<ArgumentException>(() => schedule.CopyStageSecret(KeyScheduleStage.Handshake, new byte[8]));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => schedule.CopyStageSecret((KeyScheduleStage)99, new byte[32]));
        Assert.ThrowsException<ArgumentException>(() => TlsKeySchedule.DeriveTrafficKeys(HashAlgorithmName.SHA256, new byte[32], new byte[16], new byte[8]));
        Assert.ThrowsException<ArgumentException>(() => TlsHkdf.HashLength(HashAlgorithmName.SHA512));
        Assert.ThrowsException<ArgumentException>(() => TlsHkdf.ExpandLabel(HashAlgorithmName.SHA256, new byte[32], "key"u8, [], new byte[70000]));
        Assert.ThrowsException<ArgumentException>(() => TlsHkdf.Hash(HashAlgorithmName.SHA256, [1], new byte[8]));

        using var tls12 = new Tls12KeySchedule(HashAlgorithmName.SHA256);
        Assert.ThrowsException<ArgumentException>(() => tls12.ImportMasterSecret(new byte[16]));
        tls12.ImportMasterSecret(new byte[48]);
        Assert.ThrowsException<ArgumentException>(() => tls12.CopyMasterSecret(new byte[16]));
        Assert.ThrowsException<ArgumentException>(() => tls12.ExpandKeyBlock(new byte[32], new byte[32], new byte[16], new byte[32], new byte[4], new byte[4]));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => tls12.ExpandKeyBlock(new byte[32], new byte[32], new byte[80], new byte[80], [], []));
        Assert.ThrowsException<ArgumentException>(() => tls12.ComputeFinishedVerifyData(true, new byte[16], new byte[12]));
        Assert.ThrowsException<ArgumentException>(() => tls12.ComputeExtendedMasterSecret(new byte[48], new byte[16]));

        using var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        transcript.Append([]);
        Assert.ThrowsException<ArgumentException>(() => transcript.CurrentHash(new byte[8]));
        Assert.ThrowsException<InvalidOperationException>(() => transcript.Append(new byte[TranscriptStore.MaxTranscriptBytes + 1]));
        Assert.ThrowsException<InvalidOperationException>(() => transcript.HashWith(new byte[TranscriptStore.MaxTranscriptBytes + 1], new byte[32]));
        Assert.ThrowsException<ArgumentException>(() => transcript.HashWith([1], new byte[8]));
    }

    [TestMethod]
    public void CertificateChecksRejectTheWrongKeyFamilyAndATruncatedChain()
    {
        using X509Certificate2 ecdsa = Issue();
        byte[] content = new byte[32];
        Assert.IsFalse(TlsCertificateVerifier.VerifyTls12(ecdsa, 0x0403, ecdsaSuite: true, content, []));
        Assert.IsFalse(TlsCertificateVerifier.VerifyTls12(ecdsa, 0x0804, ecdsaSuite: false, content, new byte[32]));
        Assert.IsFalse(TlsCertificateVerifier.VerifyTls12(ecdsa, 0x0603, ecdsaSuite: true, content, new byte[8]));
        Assert.IsFalse(TlsCertificateVerifier.Verify(ecdsa, 0x0806, content, new byte[32]));
        Assert.IsFalse(TlsCertificateVerifier.Verify(ecdsa, 0x080B, content, new byte[32]));

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=rsa", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 rsaCert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.IsFalse(TlsCertificateVerifier.VerifyTls12(rsaCert, 0x0401, ecdsaSuite: false, content, new byte[8]));

        var chainError = Assert.ThrowsException<AuthenticationException>(() =>
            TlsCertificateDecision.ThrowIfRejected(SslPolicyErrors.RemoteCertificateChainErrors, null, null, null, null));
        StringAssert.Contains(chainError.Message, TlsCertificateDecision.RemoteCertificateInvalid);

        Assert.AreEqual(SslPolicyErrors.RemoteCertificateChainErrors, TlsChainValidator.EvaluateTls12([0x00, 0x00], "localhost", null).Errors);
        byte[] garbage = [0x00, 0x00, 0x01, 0x00, 0x00, 0x00];
        Assert.AreEqual(SslPolicyErrors.RemoteCertificateChainErrors, TlsChainValidator.Evaluate(garbage, "localhost", null, serverCertificate: true).Errors);

        var many = new byte[101 * 4];
        for (int i = 0; i < 101; i++)
        {
            many[(i * 4) + 2] = 1;
            many[(i * 4) + 3] = 0x30;
        }

        Assert.AreEqual(SslPolicyErrors.RemoteCertificateChainErrors, TlsChainValidator.EvaluateTls12(many, null, null).Errors);

        var extensions = new byte[49 * 4];
        for (int i = 0; i < 49; i++)
        {
            ushort type = (ushort)(0xF000 + i);
            extensions[i * 4] = (byte)(type >> 8);
            extensions[(i * 4) + 1] = (byte)type;
        }

        Assert.IsFalse(ExtensionRules.TryValidate(HandshakeMessageKind.ClientHello, extensions, out HandshakeAlert tooMany));
        Assert.AreEqual(HandshakeAlert.DecodeError, tooMany);
        Assert.IsFalse(ExtensionRules.TryValidate(HandshakeMessageKind.ClientHello, [0x00, 0x00], out HandshakeAlert truncated));
        Assert.AreEqual(HandshakeAlert.DecodeError, truncated);
        Assert.IsFalse(ExtensionRules.IsAllowed((HandshakeMessageKind)99, ExtensionType.ServerName));
        Assert.IsTrue(ExtensionRules.IsAllowed(HandshakeMessageKind.NewSessionTicket, ExtensionType.EarlyData));
        Assert.IsFalse(ExtensionRules.IsAllowed(HandshakeMessageKind.NewSessionTicket, ExtensionType.ServerName));
    }

    [TestMethod]
    public void KeyExchangeRejectsAnUnknownGroupALowOrderShareAndABadNistPoint()
    {
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => KeyExchangeGroups.Create((NamedGroup)0xFFFF));

        var entropy = new SystemEntropy();
        var hybridGroup = new HybridKeyExchange(forceManaged: true);
        using IPrivateKeyShare hybrid = hybridGroup.GenerateKeyShare(entropy);
        byte[] clientShare = new byte[hybridGroup.PublicKeyLength];
        hybrid.WritePublicKey(clientShare);
        Assert.AreEqual(NamedGroup.X25519MlKem768, hybridGroup.Group);
        byte[] agreedServer = new byte[HybridKeyExchange.ServerShareLength];
        byte[] agreedSecret = new byte[HybridKeyExchange.SharedLength];
        Assert.IsTrue(hybridGroup.TryEncapsulate(clientShare, entropy, agreedServer, agreedSecret, out _, out _));
        byte[] clientSecret = new byte[HybridKeyExchange.SharedLength];
        Assert.IsTrue(hybrid.TryComputeSharedSecret(agreedServer, clientSecret, out int agreedWritten));
        Assert.AreEqual(HybridKeyExchange.SharedLength, agreedWritten);
        Assert.IsTrue(clientSecret.AsSpan().SequenceEqual(agreedSecret), "the two sides derived different hybrid secrets");
        agreedServer.AsSpan(HybridKeyExchange.CiphertextLength).Clear();
        Assert.IsFalse(hybrid.TryComputeSharedSecret(agreedServer, clientSecret, out _), "an all-zero X25519 half is a low-order share");
        Assert.IsFalse(hybrid.TryComputeSharedSecret(new byte[HybridKeyExchange.ServerShareLength], clientSecret, out _));

        clientShare.AsSpan(HybridKeyExchange.EncapsulationKeyLength).Clear();
        byte[] serverShare = new byte[HybridKeyExchange.ServerShareLength];
        byte[] secret = new byte[HybridKeyExchange.SharedLength];
        Assert.IsFalse(hybridGroup.TryEncapsulate(clientShare, entropy, serverShare, secret, out _, out _));
        Assert.IsFalse(hybrid.TryComputeSharedSecret(new byte[8], secret, out _));
        hybrid.Dispose();
        hybrid.Dispose();

        var nist = new NistKeyExchange(NamedGroup.Secp256r1, ECCurveNamed.P256);
        Assert.IsFalse(nist.TryEncapsulate([], entropy, [], [], out _, out _));
        Assert.ThrowsException<ArgumentException>(() => nist.Import(new byte[16], new byte[10]));
        using IPrivateKeyShare share = nist.GenerateKeyShare(entropy);
        byte[] peer = new byte[65];
        peer[0] = 0x02;
        Assert.IsFalse(share.TryComputeSharedSecret(peer, new byte[32], out _));

        if (MLKem.IsSupported)
        {
            IMlKem768 platform = MlKem768.Create();
            Assert.ThrowsException<NotSupportedException>(() => platform.GenerateKeyPair(
                new byte[ManagedMlKem768.EncapsulationKeyLength],
                new byte[ManagedMlKem768.DecapsulationKeyLength],
                new byte[32],
                new byte[32]));
            Assert.ThrowsException<NotSupportedException>(() => platform.TryEncapsulate(
                new byte[ManagedMlKem768.EncapsulationKeyLength],
                new byte[32],
                new byte[ManagedMlKem768.CiphertextLength],
                new byte[32]));
            Assert.IsFalse(platform.TryDecapsulate(
                new byte[ManagedMlKem768.DecapsulationKeyLength],
                new byte[ManagedMlKem768.CiphertextLength],
                new byte[32]));
        }

        Assert.ThrowsException<ArgumentException>(() => ManagedMlKem768.Instance.GenerateKeyPair(new byte[4], new byte[4], new byte[32], new byte[32]));
        Assert.IsFalse(ManagedMlKem768.Instance.TryEncapsulate(new byte[4], new byte[32], new byte[4], new byte[4]));
        Assert.IsFalse(ManagedMlKem768.Instance.TryDecapsulate(new byte[4], new byte[4], new byte[4]));
    }

    [TestMethod]
    public void ACancelledWaiterDoesNotLeaveTheSingleFlightGateHeld()
    {
        var gate = new SingleFlightGate();
        gate.Enter();
        using var cancel = new CancellationTokenSource();
        ValueTask pending = gate.EnterAsync(cancel.Token);
        cancel.Cancel();
        Assert.ThrowsException<OperationCanceledException>(() => pending.AsTask().GetAwaiter().GetResult());
        gate.Exit();
        gate.Enter();
        gate.Exit();
    }

    [TestMethod]
    public void SessionCacheEvictsTheOldestTicketAndWipesItsPsk()
    {
        var cache = new MemoryTlsSessionCache();
        byte[] firstPsk = new byte[32];
        firstPsk[0] = 0x5A;
        var first = new TlsResumptionTicket(new byte[16], 3600, 1, [1], firstPsk, 0x1301, issuedUnixSeconds: 10);
        cache.Store("first.example", "chrome", first);
        for (int i = 0; i < MemoryTlsSessionCache.Capacity; i++)
        {
            cache.Store("host-" + i, "chrome", new TlsResumptionTicket(new byte[8], 3600, 1, [1], new byte[32], 0x1301, 10));
        }

        Assert.IsFalse(cache.TryGet("first.example", "chrome", 10, out _));
        Assert.IsTrue(firstPsk.AsSpan().IndexOfAnyExcept((byte)0) < 0, "the evicted PSK was left in memory");
        Assert.IsTrue(cache.TryGet("host-0", "chrome", 10, out TlsResumptionTicket kept));
        Assert.AreEqual(0x1301, kept.CipherSuite);
    }

    [TestMethod]
    public void FipsRefusalFollowsTheProbeAndAWriterCannotAdvancePastItsBuffer()
    {
        var windows = new Probe { IsWindows = true, WindowsEnabled = 1 };
        var linuxOff = new Probe { IsLinux = true, LinuxFile = "0\n" };
        var absent = new Probe { IsLinux = true, LinuxFile = null };
        try
        {
            FipsEnvironment.Use(windows);
            Assert.IsTrue(FipsEnvironment.IsEnabled());
            string? refusal = FipsEnvironment.ManagedStackRefusal(managedRequested: true, configOverride: false);
            Assert.IsNotNull(refusal);
            StringAssert.Contains(refusal, "managedStackFipsOverride");
            Assert.IsNull(FipsEnvironment.ManagedStackRefusal(managedRequested: true, configOverride: true));
            Assert.IsNull(FipsEnvironment.ManagedStackRefusal(managedRequested: false, configOverride: false));

            FipsEnvironment.Use(linuxOff);
            Assert.IsFalse(FipsEnvironment.IsEnabled());
            FipsEnvironment.Use(absent);
            Assert.IsFalse(FipsEnvironment.IsEnabled());
            FipsEnvironment.Use(new Probe { IsMacOs = true, IsLinux = true, LinuxFile = "1" });
            Assert.IsFalse(FipsEnvironment.IsEnabled());
        }
        finally
        {
            FipsEnvironment.Reset();
        }

        if (!OperatingSystem.IsLinux())
        {
            Assert.IsNull(SystemFipsProbe.Instance.LinuxFile, "a non-Linux host has no FIPS proc file");
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.IsNull(SystemFipsProbe.Instance.WindowsEnabled, "a non-Windows host has no FIPS policy key");
        }
        else
        {
            int? enabled = SystemFipsProbe.Instance.WindowsEnabled;
            Assert.IsTrue(enabled is null or 0 or 1, "FIPS policy must be absent, off, or on");
        }

        var writer = new PooledBufferWriter();
        writer.GetMemory(1);
        Assert.ThrowsException<InvalidOperationException>(() => writer.Advance(writer.WrittenCount + 10_000));
        writer.Write([1, 2, 3, 4]);
        Assert.AreEqual(4, writer.WrittenCount);
        writer.Release();
        writer.Release();

        var secret = new SecretBuffer(16);
        secret.Span[0] = 9;
        byte[] copy = new byte[16];
        secret.CopyTo(copy);
        Assert.AreEqual(9, copy[0]);
        secret.Dispose();
        secret.Dispose();
    }

    [TestMethod]
    public void AReassemblerGrowsUpToTheHardCapAndThenStops()
    {
        var capped = new HandshakeReassembler(HandshakeFraming.HardMaxMessageBytes);
        Assert.IsTrue(capped.TryAppend(new byte[1 << 20], out _), "a message inside the hard cap is accepted");
        Assert.IsTrue(capped.TryAppend(new byte[4], out _), "the cap includes the four-byte handshake header");
        Assert.IsFalse(capped.TryAppend([1], out HandshakeAlert past), "one byte past the hard cap is a decode error");
        Assert.AreEqual(HandshakeAlert.DecodeError, past);
    }

    [TestMethod]
    public void CertificateVerifyRejectsTheWrongFamilyAndABrokenSignature()
    {
        using X509Certificate2 ecdsa = Issue();
        byte[] content = [1, 2, 3, 4];
        Assert.IsFalse(TlsCertificateVerifier.Verify(ecdsa, 0x0805, content, [0x01]), "rsa_pss_rsae_sha384 is not an ECDSA leaf");
        Assert.IsFalse(TlsCertificateVerifier.Verify(ecdsa, 0x080A, content, [0x01]), "rsa_pss_pss_sha384 is not an ECDSA leaf");
        Assert.IsFalse(TlsCertificateVerifier.Verify(ecdsa, 0xFFFF, content, [0x01]));
        Assert.IsFalse(TlsCertificateVerifier.VerifyTls12(ecdsa, 0x0804, ecdsaSuite: true, content, [0x01]), "an RSA scheme does not authenticate an ECDSA suite");
        Assert.IsFalse(TlsCertificateVerifier.VerifyTls12(ecdsa, 0x0403, ecdsaSuite: true, content, [0x00]), "a truncated ECDSA signature does not verify");
        Assert.IsFalse(TlsCertificateVerifier.VerifyTls12(ecdsa, 0x0603, ecdsaSuite: true, content, [0x30, 0x00]), "ecdsa_secp521r1_sha512 does not match a P-256 leaf");
    }

    [TestMethod]
    public void AnEmptyChainIsMissingAndAHundredAndFirstCertificateIsRejected()
    {
        using (TlsCertificateCheck empty = TlsChainValidator.EvaluateTls12([], "localhost", null))
        {
            Assert.AreEqual(SslPolicyErrors.RemoteCertificateNotAvailable, empty.Errors);
        }

        using X509Certificate2 certificate = Issue();
        byte[] raw = certificate.RawData;
        int entry = 3 + raw.Length + 2;
        byte[] list = new byte[(entry * 100) + 3];
        for (int i = 0; i < 100; i++)
        {
            int at = i * entry;
            list[at] = (byte)(raw.Length >> 16);
            list[at + 1] = (byte)(raw.Length >> 8);
            list[at + 2] = (byte)raw.Length;
            raw.CopyTo(list, at + 3);
        }

        using (TlsCertificateCheck tooMany = TlsChainValidator.Evaluate(list, "localhost", null, serverCertificate: true))
        {
            Assert.AreEqual(SslPolicyErrors.RemoteCertificateChainErrors, tooMany.Errors);
        }

        byte[] one = new byte[3 + raw.Length + 2 + 3];
        one[1] = (byte)(raw.Length >> 8);
        one[2] = (byte)raw.Length;
        raw.CopyTo(one, 3);
        one[3 + raw.Length] = 0;
        one[3 + raw.Length + 1] = 3;
        using TlsCertificateCheck truncated = TlsChainValidator.Evaluate(one, "localhost", null, serverCertificate: true);
        Assert.IsNull(truncated.StapledStatus, "a truncated status extension is not a stapled response");
        Assert.IsNull(truncated.SignedCertificateTimestamps);
        Assert.AreNotEqual(SslPolicyErrors.RemoteCertificateNotAvailable, truncated.Errors);
    }

    [TestMethod]
    public void ATicketKeyRotatesAfterADayAndThePreviousKeyStillOpens()
    {
        using var tickets = new MemoryTicketProtector();
        byte[] plain = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] first = tickets.Protect(plain);
        tickets.UnixTimeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (24 * 60 * 60);
        byte[] second = tickets.Protect(plain);
        Assert.AreNotEqual(first[0], second[0], "a day later the ticket is sealed under the other key");

        byte[] opened = new byte[plain.Length];
        Assert.IsTrue(tickets.TryUnprotect(first, opened, out int written));
        Assert.AreEqual(plain.Length, written);
        CollectionAssert.AreEqual(plain, opened);
        Assert.IsTrue(tickets.TryUnprotect(second, opened, out written));
        Assert.AreEqual(plain.Length, written);

        Assert.IsFalse(tickets.TryUnprotect(first[..10], opened, out _), "a ticket shorter than its tag is rejected");
        byte[] badId = (byte[])second.Clone();
        badId[0] = 2;
        Assert.IsFalse(tickets.TryUnprotect(badId, opened, out _), "key id 2 was never issued");
        Assert.IsFalse(tickets.TryUnprotect(second, new byte[4], out _), "the plaintext does not fit");
        var info = new TlsClientHelloInfo("tickets.example", first);
        Assert.AreEqual("tickets.example", info.ServerName);
        CollectionAssert.AreEqual(first, info.RawHello);

        tickets.Dispose();
        Assert.IsFalse(tickets.TryUnprotect(second, opened, out _), "a disposed protector does not open tickets");
        tickets.Dispose();
    }

    [TestMethod]
    public void ManagedSha3AgreesWithThePlatformOnAShortMessage()
    {
        byte[] expectedEmpty =
        [
            0xA7, 0xFF, 0xC6, 0xF8, 0xBF, 0x1E, 0xD7, 0x66,
            0x51, 0xC1, 0x47, 0x56, 0xA0, 0x61, 0xD6, 0x62,
            0xF5, 0x80, 0xFF, 0x4D, 0xE4, 0x3B, 0x49, 0xFA,
            0x82, 0xD8, 0x0A, 0x4B, 0x80, 0xF8, 0x43, 0x4A,
        ];
        byte[] managed = new byte[32];
        Keccak.Create(forceManaged: true).Sha3_256([], managed);
        CollectionAssert.AreEqual(expectedEmpty, managed);

        byte[] one = [0x61];
        Keccak.Create(forceManaged: true).Sha3_256(one, managed);
        if (SHA3_256.IsSupported)
        {
            byte[] platform = new byte[32];
            Keccak.Create(forceManaged: false).Sha3_256(one, platform);
            CollectionAssert.AreEqual(platform, managed, "the managed permutation disagreed with the platform");
        }
        else
        {
            Assert.AreNotEqual(0, managed[0]);
        }
    }

    private static void RejectsHello(ushort version, byte[]? extensions, byte alert)
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        AdvanceExpectingAlert(client, ServerHello(0xC02B, version, random: null, extensions), output, alert);
    }

    private static TlsEngine ReachKeyExchange()
    {
        TlsEngine client = new(TlsRole.Client, serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        client.Advance(ServerHello(0xC02B, 0x0303, random: null, extensions: null), out _, output);
        using X509Certificate2 certificate = Issue();
        client.Advance(Certificate(certificate), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State);
        client.Resume(true, output);
        Assert.AreEqual(TlsEngineState.WaitTls12ServerKeyExchange, client.State);
        return client;
    }

    private static TlsEngine ReachSignedKeyExchange(out byte[] clientRandom)
    {
        TlsEngine client = new(TlsRole.Client, serverName: "localhost") { EnabledProtocols = SslProtocols.Tls12 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        clientRandom = hello.AsSpan(11, 32).ToArray();
        byte[] serverRandom = new byte[32];
        serverRandom.AsSpan().Fill(0x11);
        client.Advance(ServerHello(0xC02B, 0x0303, serverRandom, extensions: null), out _, output);
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 certificate = Issue(signer);
        client.Advance(Certificate(certificate), out _, output);
        client.Resume(true, output);

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ECParameters parameters = ecdh.ExportParameters(false);
        byte[] point = new byte[65];
        point[0] = 0x04;
        CopyCoordinate(parameters.Q.X, point.AsSpan(1, 32));
        CopyCoordinate(parameters.Q.Y, point.AsSpan(33, 32));
        byte[] exchange = KeyExchangeBody(0x0017, point);
        byte[] signed = new byte[64 + exchange.Length];
        clientRandom.CopyTo(signed, 0);
        serverRandom.CopyTo(signed, 32);
        exchange.CopyTo(signed, 64);
        byte[] signature = signer.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        client.Advance(KeyExchange(0x0017, point, signature), out _, output);
        return client;
    }

    private static void AdvanceExpectingAlert(TlsEngine engine, byte[] flight, TlsOutput output, byte alert)
    {
        try
        {
            engine.Advance(flight, out _, output);
        }
        catch (Exception ex) when (ex is TlsAlertException or AuthenticationException)
        {
        }

        Assert.AreEqual(TlsEngineState.Closed, engine.State, "the illegal flight was accepted");
        Assert.AreEqual(alert, engine.LastLocalAlert);
    }

    private static byte[] ServerHello(ushort cipher, ushort version, byte[]? random, byte[]? extensions)
    {
        random ??= new byte[32];
        int extensionBytes = extensions?.Length ?? 0;
        int body = 2 + 32 + 1 + 2 + 1 + (extensionBytes == 0 ? 0 : 2 + extensionBytes);
        var handshake = new byte[4 + body];
        handshake[0] = 2;
        handshake[2] = (byte)(body >> 8);
        handshake[3] = (byte)body;
        handshake[4] = (byte)(version >> 8);
        handshake[5] = (byte)version;
        random.CopyTo(handshake.AsSpan(6, 32));
        int cipherAt = 39;
        handshake[cipherAt] = (byte)(cipher >> 8);
        handshake[cipherAt + 1] = (byte)cipher;
        if (extensionBytes > 0)
        {
            int extensionAt = cipherAt + 3;
            handshake[extensionAt] = (byte)(extensionBytes >> 8);
            handshake[extensionAt + 1] = (byte)extensionBytes;
            extensions!.CopyTo(handshake.AsSpan(extensionAt + 2));
        }

        return Record(22, handshake);
    }

    private static byte[] Certificate(X509Certificate2 certificate)
    {
        byte[] der = certificate.RawData;
        int list = 3 + der.Length;
        var body = new byte[3 + list];
        body[0] = (byte)(list >> 16);
        body[1] = (byte)(list >> 8);
        body[2] = (byte)list;
        body[3] = (byte)(der.Length >> 16);
        body[4] = (byte)(der.Length >> 8);
        body[5] = (byte)der.Length;
        der.CopyTo(body, 6);
        return Handshake(11, body);
    }

    private static byte[] KeyExchange(ushort namedCurve, byte[] point, byte[] signature)
    {
        byte[] parameters = KeyExchangeBody(namedCurve, point);
        var body = new byte[parameters.Length + 2 + 2 + signature.Length];
        parameters.CopyTo(body, 0);
        int at = parameters.Length;
        body[at] = 0x04;
        body[at + 1] = 0x03;
        body[at + 2] = (byte)(signature.Length >> 8);
        body[at + 3] = (byte)signature.Length;
        signature.CopyTo(body, at + 4);
        return Handshake(12, body);
    }

    private static byte[] KeyExchangeBody(ushort namedCurve, byte[] point)
    {
        var body = new byte[4 + point.Length];
        body[0] = 3;
        body[1] = (byte)(namedCurve >> 8);
        body[2] = (byte)namedCurve;
        body[3] = (byte)point.Length;
        point.CopyTo(body, 4);
        return body;
    }

    private static byte[] Message(HandshakeType type, byte[] body)
    {
        var message = new byte[4 + body.Length];
        message[0] = (byte)type;
        message[2] = (byte)(body.Length >> 8);
        message[3] = (byte)body.Length;
        body.CopyTo(message, 4);
        return message;
    }

    private static byte[] Handshake(byte type, byte[] body) => Record(22, Message((HandshakeType)type, body));

    private static byte[] Extension(ushort type, byte[] data)
    {
        var bytes = new byte[4 + data.Length];
        bytes[0] = (byte)(type >> 8);
        bytes[1] = (byte)type;
        bytes[2] = (byte)(data.Length >> 8);
        bytes[3] = (byte)data.Length;
        data.CopyTo(bytes, 4);
        return bytes;
    }

    private static byte[] Record(byte contentType, byte[] fragment)
    {
        var record = new byte[5 + fragment.Length];
        record[0] = contentType;
        record[1] = 3;
        record[2] = 3;
        record[3] = (byte)(fragment.Length >> 8);
        record[4] = (byte)fragment.Length;
        fragment.CopyTo(record, 5);
        return record;
    }

    private static void CopyCoordinate(byte[]? source, Span<byte> destination)
    {
        destination.Clear();
        if (source is null || source.Length == 0)
        {
            return;
        }

        int length = Math.Min(source.Length, destination.Length);
        source.AsSpan(source.Length - length, length).CopyTo(destination[(destination.Length - length)..]);
    }

    private static X509Certificate2 Issue()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Issue(key);
    }

    private static X509Certificate2 Issue(ECDsa key)
    {
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class Probe : IFipsProbe
    {
        public bool IsWindows { get; init; }

        public bool IsLinux { get; init; }

        public bool IsMacOs { get; init; }

        public int? WindowsEnabled { get; init; }

        public string? LinuxFile { get; init; }
    }

    private sealed class ArrayBufferWriter : System.Buffers.IBufferWriter<byte>
    {
        public void Advance(int count)
        {
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => new byte[Math.Max(sizeHint, 1)];

        public Span<byte> GetSpan(int sizeHint = 0) => new byte[Math.Max(sizeHint, 1)];
    }

    private sealed class ShortBufferWriter : System.Buffers.IBufferWriter<byte>
    {
        public void Advance(int count) => throw new InvalidOperationException();

        public Memory<byte> GetMemory(int sizeHint = 0) => new byte[1];

        public Span<byte> GetSpan(int sizeHint = 0) => new byte[1];
    }
}
