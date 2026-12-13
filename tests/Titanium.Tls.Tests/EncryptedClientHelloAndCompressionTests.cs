using System;
using System.IO.Compression;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// The two handshake messages a managed client must accept but did not: the RFC 9849
/// <c>encrypted_client_hello</c> retry_configs in EncryptedExtensions, and the RFC 8879
/// <c>CompressedCertificate</c> that replaces a server Certificate.
/// </summary>
[TestClass]
public sealed class EncryptedClientHelloAndCompressionTests
{
    private const byte UnexpectedMessage = 10;
    private const byte BadCertificate = 42;
    private const byte IllegalParameter = 47;
    private const byte DecodeError = 50;
    private const byte UnsupportedExtension = 110;

    [TestMethod]
    public void GreaseOuterHelloOffersEncryptedClientHello()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        Assert.IsTrue(ContainsExtension(output.Bytes.ToArray(), ExtensionType.EncryptedClientHello));
    }

    [TestMethod]
    public void EncryptedClientHelloRetryConfigsAreAcceptedWhenOffered()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        Assert.IsTrue(ContainsExtension(output.Bytes.ToArray(), ExtensionType.EncryptedClientHello));

        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), encryptedExtensions: EncryptedExtensions(EchRetryConfigs()));
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateRequestOrCertificate, client.State, AlertName(output));
    }

    [TestMethod]
    public void MalformedEncryptedClientHelloRetryConfigsAreDecodeError()
    {
        // An ECHConfigList whose length prefix runs past the end of the extension body.
        byte[] malformed = [0x00, 0x10, 0x00, 0x01, 0xFE];
        Assert.AreEqual(DecodeError, GreaseClientAlert(EncryptedExtensions(malformed)));

        // The length prefix agrees with the body, but the single ECHConfig inside is truncated.
        Assert.AreEqual(DecodeError, GreaseClientAlert(EncryptedExtensions([0x00, 0x02, 0xFE, 0x0D])));

        // A length-prefixed config whose contents do not parse.
        Assert.AreEqual(DecodeError, GreaseClientAlert(EncryptedExtensions(RetryConfig(version: ExtensionType.EncryptedClientHello, contents: [0x01, 0x02]))));

        // An empty ECHConfigList is not a list.
        Assert.AreEqual(DecodeError, GreaseClientAlert(EncryptedExtensions([0x00, 0x00])));
    }

    [TestMethod]
    public void UnknownEncryptedClientHelloVersionIsSkippedByItsLength()
    {
        // RFC 9849 section 4: version is skipped by length so a newer version does not break an older client.
        byte[] future = RetryConfig(version: 0xFE0E, contents: [0xDE, 0xAD, 0xBE, 0xEF]);
        Assert.IsTrue(HandshakeMessages.TryValidateEchConfigList(future));

        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), encryptedExtensions: EncryptedExtensions(future));
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateRequestOrCertificate, client.State);
    }

    [TestMethod]
    public void EncryptedClientHelloRetryConfigsAreRejectedWhenTheHelloDidNotOfferIt()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        client.Advance([], out _, output);
        Assert.IsFalse(ContainsExtension(output.Bytes.ToArray(), ExtensionType.EncryptedClientHello));

        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), encryptedExtensions: EncryptedExtensions(EchRetryConfigs()));
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        Assert.AreEqual(UnsupportedExtension, server.ClientAlert(output.Bytes.ToArray(), application: false));
        Assert.AreEqual(TlsEngineState.Closed, client.State);
    }

    [TestMethod]
    public void EncryptedClientHelloIsStillRefusedInServerHello()
    {
        // The allow-list change is scoped to EncryptedExtensions. A ServerHello that carries it stays illegal_parameter.
        Assert.IsFalse(ExtensionRules.IsAllowed(HandshakeMessageKind.ServerHello, ExtensionType.EncryptedClientHello));
        Assert.IsFalse(ExtensionRules.IsAllowed(HandshakeMessageKind.ServerHelloTls12, ExtensionType.EncryptedClientHello));
        Assert.IsFalse(ExtensionRules.IsAllowed(HandshakeMessageKind.Certificate, ExtensionType.EncryptedClientHello));
        Assert.IsTrue(ExtensionRules.IsAllowed(HandshakeMessageKind.EncryptedExtensions, ExtensionType.EncryptedClientHello));
    }

    [TestMethod]
    public void BrotliCompressedCertificateCompletesTheHandshake()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", maxHandshakeMessage: 131072) { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        Assert.IsTrue(ContainsExtension(hello, ExtensionType.CompressCertificate));

        using var server = ScriptedServer.Accept(hello, compressCertificateWith: CertificateCompression.Brotli);
        Assert.AreEqual(25, server.CertificateWireMessage[0], "The server sent a CompressedCertificate.");

        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        client.Advance(server.Encrypted(server.CertificateWireMessage), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State, AlertName(output));
        Assert.AreEqual(TlsEventKind.ServerCertificateReceived, output.Event(0).Kind);
        Assert.AreEqual(SslPolicyErrors.RemoteCertificateChainErrors, client.ServerCertificateErrors);

        client.Resume(true, output);
        client.Advance(server.EncryptedCertificateVerifyMessage(), out _, output);
        client.Advance(server.EncryptedFinishedMessage(), out _, output);
        Assert.AreEqual(TlsEngineState.Connected, client.State, AlertName(output));

        // The client Finished proves the transcript kept the CompressedCertificate bytes and not a Certificate.
        server.VerifyClientFinished(output.Bytes.ToArray());
    }

    [TestMethod]
    public void CompressedCertificateWithAWrongFinishedIsDecryptError()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);

        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), compressCertificateWith: CertificateCompression.Brotli);
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        client.Advance(server.Encrypted(server.CertificateWireMessage), out _, output);
        client.Resume(true, output);
        client.Advance(server.EncryptedCertificateVerifyMessage(), out _, output);
        client.Advance(server.EncryptedWrongFinished(), out _, output);
        Assert.AreEqual(51, server.ClientAlert(output.Bytes.ToArray(), application: false));
    }

    [TestMethod]
    public void CompressedCertificateIsAdmittedAfterACertificateRequest()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), compressCertificateWith: CertificateCompression.Brotli);
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        client.Advance(server.EncryptedCertificateRequestMessage(), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificate, client.State);

        // WaitCertificate is the only certificate state left once a CertificateRequest arrived. A CompressedCertificate
        // there is the answer to the request, and the body is processed exactly as a Certificate would be.
        client.Advance(server.Encrypted(server.CertificateWireMessage), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State, "alert=" + client.LastLocalAlert + " " + AlertName(output));
        Assert.AreEqual(TlsEventKind.ServerCertificateReceived, output.Event(0).Kind);
    }

    [TestMethod]
    public void UnsolicitedCompressedCertificateIsUnexpectedMessage()
    {
        // The plain engine hello does not offer compress_certificate at all.
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        client.Advance([], out _, output);
        Assert.IsFalse(ContainsExtension(output.Bytes.ToArray(), ExtensionType.CompressCertificate));

        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), compressCertificateWith: CertificateCompression.Brotli);
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        client.Advance(server.Encrypted(server.CertificateWireMessage), out _, output);
        Assert.AreEqual(UnexpectedMessage, server.ClientAlert(output.Bytes.ToArray(), application: false));
        Assert.AreEqual(TlsEngineState.Closed, client.State);
    }

    [TestMethod]
    public void CompressedCertificateWithAnUnofferedAlgorithmIsIllegalParameter()
    {
        // The profile offers brotli (2) only. zlib (1) is a real RFC 8879 algorithm that this client cannot decompress.
        Assert.AreEqual(IllegalParameter, CompressedCertificateAlert(1, BrotliCompress(CertificateBody())));
    }

    [TestMethod]
    public void CompressedCertificateWithACorruptPayloadIsBadCertificate()
    {
        byte[] certificate = CertificateBody();
        byte[] body = BrotliCompress(certificate);
        body.AsSpan().Fill(0xFF);
        Assert.AreEqual(BadCertificate, RawCompressedCertificateAlert(CertificateCompression.Brotli, body, certificate.Length));
    }

    [TestMethod]
    public void CompressedCertificateWithATruncatedPayloadIsBadCertificate()
    {
        byte[] certificate = CertificateBody();
        byte[] body = BrotliCompress(certificate);
        Assert.AreEqual(BadCertificate, RawCompressedCertificateAlert(CertificateCompression.Brotli, body.AsSpan(0, body.Length - 3).ToArray(), certificate.Length));
    }

    [TestMethod]
    public void CompressedCertificateWithALengthMismatchIsBadCertificate()
    {
        byte[] certificate = CertificateBody();
        byte[] body = BrotliCompress(certificate);
        byte longer = RawCompressedCertificateAlert(CertificateCompression.Brotli, body, certificate.Length + 1);
        byte shorter = RawCompressedCertificateAlert(CertificateCompression.Brotli, body, certificate.Length - 1);
        Assert.AreEqual(BadCertificate, longer, "claimed one byte too many");
        Assert.AreEqual(BadCertificate, shorter, "claimed one byte too few");
    }

    [TestMethod]
    public void CompressedCertificateClaimingNoOutputIsDecodeError()
    {
        // The field describes a Certificate body, and a TLS 1.3 Certificate body is never empty:
        // it always carries the request_context length and a certificate_list length.
        byte[] certificate = CertificateBody();
        Assert.AreEqual(DecodeError, RawCompressedCertificateAlert(CertificateCompression.Brotli, BrotliCompress(certificate), 0));
    }

    [TestMethod]
    public void CompressedCertificateOverTheMessageCeilingIsRefusedBeforeAllocation()
    {
        // 0xFFFFFF is the largest uncompressed_length the three-byte field can carry.
        byte[] certificate = CertificateBody();
        byte[] body = BrotliCompress(certificate);
        Assert.AreEqual(BadCertificate, RawCompressedCertificateAlert(CertificateCompression.Brotli, body, 0xFFFFFF));
        Assert.AreEqual(BadCertificate, RawCompressedCertificateAlert(CertificateCompression.Brotli, body, 131073));
    }

    [TestMethod]
    public void CompressedCertificateTranscriptUsesTheWireMessageNotTheDecompressedCertificate()
    {
        // RFC 8879 section 4: the transcript carries the CompressedCertificate bytes. A server that instead
        // hashed a decompressed Certificate signs a different hash, so the client must reject its
        // CertificateVerify with decrypt_error. This is the exact mistake the rule exists to prevent.
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);

        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), compressCertificateWith: CertificateCompression.Brotli, transcriptUsesDecompressedCertificate: true);
        Assert.AreEqual(25, server.CertificateWireMessage[0]);

        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        client.Advance(server.Encrypted(server.CertificateWireMessage), out _, output);
        Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State, AlertName(output));
        client.Resume(true, output);

        client.Advance(server.EncryptedCertificateVerifyMessage(), out _, output);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(51, server.ClientAlert(output.Bytes.ToArray(), application: false));
    }

    [TestMethod]
    public void CompressedCertificateWithAMalformedCertificateBodyIsDecodeError()
    {
        // The stream decompresses cleanly, but the bytes are not a TLS 1.3 Certificate body: the
        // request_context length prefix is larger than the bytes that follow it.
        byte[] garbage = BrotliCompress([0x20, 0x00, 0x00, 0x01]);
        Assert.AreEqual(DecodeError, CompressedCertificateAlert(CertificateCompression.Brotli, garbage));
    }

    [TestMethod]
    public void CertificateCompressionBoundsAreCheckedBeforeDecompression()
    {
        byte[] compressed = BrotliCompress([1, 2, 3, 4]);
        var output = new byte[8];

        Assert.IsFalse(CertificateCompression.IsWithinBounds(CertificateCompression.Brotli, compressed, 0, 131072));
        Assert.IsFalse(CertificateCompression.IsWithinBounds(CertificateCompression.Brotli, compressed, -1, 131072));
        Assert.IsFalse(CertificateCompression.IsWithinBounds(CertificateCompression.Brotli, compressed, 4, 3));
        Assert.IsFalse(CertificateCompression.IsWithinBounds(1, compressed, 4, 131072));
        Assert.IsFalse(CertificateCompression.IsWithinBounds(CertificateCompression.Brotli, [], 4, 131072));
        Assert.IsTrue(CertificateCompression.IsWithinBounds(CertificateCompression.Brotli, compressed, 4, 131072));

        // A destination shorter than the claimed length is a refusal, not an overrun.
        Assert.IsFalse(CertificateCompression.TryDecompress(CertificateCompression.Brotli, compressed, 4, 131072, output.AsSpan(0, 3), out _, out HandshakeAlert shortDestination));
        Assert.AreEqual(HandshakeAlert.BadCertificate, shortDestination);

        Assert.IsTrue(CertificateCompression.TryDecompress(CertificateCompression.Brotli, compressed, 4, 131072, output, out int written, out HandshakeAlert ok));
        Assert.AreEqual(4, written);
        Assert.AreEqual(default(HandshakeAlert), ok);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, output.AsSpan(0, 4).ToArray());
    }

    [TestMethod]
    public void CompressionAlgorithmListMustBeAnEvenNonEmptyVector()
    {
        // RFC 8879 section 3: algorithms<2..2^8-2>, so the vector length is one byte.
        var algorithms = new ushort[4];
        Assert.IsTrue(HandshakeMessages.TryReadCompressionAlgorithms([0x02, 0x00, 0x02], algorithms, out int count));
        Assert.AreEqual(1, count);
        Assert.AreEqual(CertificateCompression.Brotli, algorithms[0]);

        Assert.IsTrue(HandshakeMessages.TryReadCompressionAlgorithms([0x04, 0x00, 0x01, 0x00, 0x02], algorithms, out int both));
        Assert.AreEqual(2, both);

        // An empty vector, an odd length, a short body, and a length that overruns the body are all refused.
        Assert.IsFalse(HandshakeMessages.TryReadCompressionAlgorithms([0x00], algorithms, out _));
        Assert.IsFalse(HandshakeMessages.TryReadCompressionAlgorithms([0x03, 0x00, 0x02, 0x01], algorithms, out _));
        Assert.IsFalse(HandshakeMessages.TryReadCompressionAlgorithms([0x02, 0x00], algorithms, out _));
        Assert.IsFalse(HandshakeMessages.TryReadCompressionAlgorithms([0x04, 0x00, 0x02], algorithms, out _));

        // More algorithms than the destination holds is a refusal, not an overrun.
        Assert.IsFalse(HandshakeMessages.TryReadCompressionAlgorithms([0x06, 0x00, 0x02, 0x00, 0x02, 0x00, 0x02], new ushort[2], out _));
    }

    [TestMethod]
    public void CompressedCertificateParserRejectsAnEmptyCompressedField()
    {
        // algorithm, uncompressed_length, then a zero-length compressed_certificate_message.
        byte[] message = [25, 0, 0, 8, 0x00, 0x02, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00];
        Assert.IsFalse(HandshakeMessages.TryReadCompressedCertificate(message, out _, out _, out _, out HandshakeAlert alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
    }

    /// <summary>
    /// Sends one CompressedCertificate to a profile client and returns the alert it closed with.
    /// </summary>
    private static byte CompressedCertificateAlert(ushort algorithm, byte[] certificateBody)
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray());
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        client.Advance(server.EncryptHandshake(ScriptedServer.CompressedCertificateMessage(algorithm, certificateBody)), out _, output);
        byte alert = server.ClientAlert(output.Bytes.ToArray(), application: false);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        return alert;
    }

    /// <summary>
    /// Sends one CompressedCertificate built from raw compressed bytes to a profile client and returns
    /// the alert description the client chose.
    /// </summary>
    private static byte RawCompressedCertificateAlert(ushort algorithm, byte[] compressed, int claimedLength)
    {
        var body = new byte[2 + 3 + 3 + compressed.Length];
        body[0] = (byte)(algorithm >> 8);
        body[1] = (byte)algorithm;
        body[2] = (byte)(claimedLength >> 16);
        body[3] = (byte)(claimedLength >> 8);
        body[4] = (byte)claimedLength;
        body[5] = (byte)(compressed.Length >> 16);
        body[6] = (byte)(compressed.Length >> 8);
        body[7] = (byte)compressed.Length;
        compressed.CopyTo(body, 8);
        var message = new byte[4 + body.Length];
        message[0] = 25;
        message[1] = (byte)(body.Length >> 16);
        message[2] = (byte)(body.Length >> 8);
        message[3] = (byte)body.Length;
        body.CopyTo(message, 4);

        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray());
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        client.Advance(server.EncryptHandshake(message), out _, output);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        return client.LastLocalAlert;
    }

    [TestMethod]
    public void EncryptedClientHelloConfirmationIsAcceptedInHelloRetryRequest()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);

        // RFC 9849 section 6.2.1: the retry may carry the eight-byte confirmation, which the client checks
        // and otherwise ignores. A cookie-only retry keeps the client's existing X25519 share valid.
        client.Advance(HelloRetry(output.Bytes.ToArray(), Extension(ExtensionType.EncryptedClientHello, EchoHelloRetryConfirmation())), out _, output);
        Assert.AreEqual(TlsEngineState.WaitServerHelloOrHrr, client.State, AlertName(output));
        Assert.IsTrue(output.Bytes.Length > 0, "the client sent a second ClientHello");
    }

    [TestMethod]
    public void AMalformedEncryptedClientHelloConfirmationIsDecodeError()
    {
        // Eight random bytes from a server that did not decrypt and the confirmation are the same size,
        // so any other length is a message the client must refuse rather than ignore.
        foreach (byte[] body in new byte[][] { [], [0x01], [0x01, 0x02, 0x03, 0x04], new byte[9] })
        {
            using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
            var output = new TlsOutput();
            client.Advance([], out _, output);
            client.Advance(HelloRetry(output.Bytes.ToArray(), Extension(ExtensionType.EncryptedClientHello, body)), out _, output);
            Assert.AreEqual(TlsEngineState.Closed, client.State, "body length " + body.Length);
            Assert.AreEqual(DecodeError, client.LastLocalAlert, "body length " + body.Length);
        }
    }

    [TestMethod]
    public void EncryptedClientHelloInHelloRetryRequestIsRejectedWhenTheHelloDidNotOfferIt()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        client.Advance([], out _, output);
        client.Advance(HelloRetry(output.Bytes.ToArray(), Extension(ExtensionType.EncryptedClientHello, new byte[8])), out _, output);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(UnsupportedExtension, client.LastLocalAlert);
    }

    [TestMethod]
    public void AMalformedEchConfigExtensionIsDecodeError()
    {        // The ECHConfigContents parses, but its extensions vector holds an entry whose body runs past the end.
        byte[] contents = EchConfigContents(extensionBodies: [0xCA, 0x34, 0x00, 0x10, 0x01, 0x02]);
        Assert.IsFalse(HandshakeMessages.TryValidateEchConfigList(RetryConfig(version: ExtensionType.EncryptedClientHello, contents: contents)));

        // An extension entry with no body at all is refused the same way.
        Assert.IsFalse(HandshakeMessages.TryValidateEchConfigList(RetryConfig(
            version: ExtensionType.EncryptedClientHello,
            contents: EchConfigContents(extensionBodies: [0xCA]))));

        // A well-formed extension of the same shape is accepted, so the check is not refusing every entry.
        Assert.IsTrue(HandshakeMessages.TryValidateEchConfigList(RetryConfig(
            version: ExtensionType.EncryptedClientHello,
            contents: EchConfigContents(extensionBodies: [0xCA, 0x34, 0x00, 0x02, 0x01, 0x02]))));
    }

    private static byte GreaseClientAlert(byte[] encryptedExtensions)
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = new ChromeFingerprintProfile() };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), encryptedExtensions: encryptedExtensions);
        client.Advance(server.ServerHelloRecord(), out _, output);
        client.Advance(server.EncryptedExtensionsMessage(), out _, output);
        byte alert = server.ClientAlert(output.Bytes.ToArray(), application: false);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        return alert;
    }

    private static string AlertName(TlsOutput output)
    {
        string alert = output.Bytes.Length == 7 ? output.Bytes[6].ToString() : "none";
        return $"bytes={output.Bytes.Length} last-alert={alert}";
    }

    private static byte[] EncryptedExtensions(byte[] extensionBody) => FrameExtension(8, ExtensionType.EncryptedClientHello, extensionBody);

    /// <summary>One extension on its own, as <see cref="HelloRetry"/> takes them.</summary>
    private static byte[] Extension(ushort type, byte[] body)
    {
        var extension = new byte[4 + body.Length];
        extension[0] = (byte)(type >> 8);
        extension[1] = (byte)type;
        extension[2] = (byte)(body.Length >> 8);
        extension[3] = (byte)body.Length;
        body.CopyTo(extension, 4);
        return extension;
    }

    /// <summary>The eight-byte ECHHelloRetryRequest confirmation.</summary>
    private static byte[] EchoHelloRetryConfirmation() => [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];

    /// <summary>
    /// A plaintext HelloRetryRequest with a cookie, so the retry is valid and the client keeps its X25519 share.
    /// <paramref name="extra"/> carries whatever extension the test is exercising.
    /// </summary>
    private static byte[] HelloRetry(byte[] clientRecord, byte[] extra)
    {
        ReadOnlySpan<byte> hello = clientRecord.AsSpan(5);
        int sessionLength = hello[38];
        ReadOnlySpan<byte> session = hello.Slice(39, sessionLength);
        var extensions = new System.Collections.Generic.List<byte>();
        extensions.AddRange(Extension(ExtensionType.SupportedVersions, [0x03, 0x04]));
        extensions.AddRange(Extension(ExtensionType.Cookie, [0x09, 0x09, 0x09]));
        extensions.AddRange(extra);

        var body = new System.Collections.Generic.List<byte>
        {
            0x03, 0x03,
            // RFC 8446 section 4.1.3: the special HelloRetryRequest random.
            0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
            0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
            (byte)session.Length,
        };
        body.AddRange(session.ToArray());
        body.Add(0x13);
        body.Add(0x01);
        body.Add(0);
        body.Add((byte)(extensions.Count >> 8));
        body.Add((byte)extensions.Count);
        body.AddRange(extensions);

        var handshake = new byte[4 + body.Count];
        handshake[0] = 2;
        handshake[1] = (byte)(body.Count >> 16);
        handshake[2] = (byte)(body.Count >> 8);
        handshake[3] = (byte)body.Count;
        body.CopyTo(handshake, 4);

        var record = new byte[5 + handshake.Length];
        record[0] = 22;
        record[1] = 3;
        record[2] = 3;
        record[3] = (byte)(handshake.Length >> 8);
        record[4] = (byte)handshake.Length;
        handshake.CopyTo(record, 5);
        return record;
    }

    private static byte[] FrameExtension(byte messageType, ushort type, byte[] body)
    {
        var extensions = new byte[4 + body.Length];
        extensions[0] = (byte)(type >> 8);
        extensions[1] = (byte)type;
        extensions[2] = (byte)(body.Length >> 8);
        extensions[3] = (byte)body.Length;
        body.CopyTo(extensions, 4);
        var message = new byte[4 + 2 + extensions.Length];
        message[0] = messageType;
        int total = 2 + extensions.Length;
        message[1] = (byte)(total >> 16);
        message[2] = (byte)(total >> 8);
        message[3] = (byte)total;
        message[4] = (byte)(extensions.Length >> 8);
        message[5] = (byte)extensions.Length;
        extensions.CopyTo(message, 6);
        return message;
    }

    /// <summary>An ECHConfigList holding one well-formed ECHConfig for version 0xfe0d.</summary>
    private static byte[] EchRetryConfigs() => RetryConfig(version: ExtensionType.EncryptedClientHello, contents: EchConfigContents());

    private static byte[] RetryConfig(ushort version, byte[] contents)
    {
        var config = new byte[4 + contents.Length];
        config[0] = (byte)(version >> 8);
        config[1] = (byte)version;
        config[2] = (byte)(contents.Length >> 8);
        config[3] = (byte)contents.Length;
        contents.CopyTo(config, 4);

        var list = new byte[2 + config.Length];
        list[0] = (byte)(config.Length >> 8);
        list[1] = (byte)config.Length;
        config.CopyTo(list, 2);
        return list;
    }

    /// <summary>
    /// An ECHConfigContents: config_id, kem_id, a 32-byte public key, one HPKE suite,
    /// maximum_name_length, public_name, and an extensions vector holding <paramref name="extensionBodies"/>.
    /// </summary>
    private static byte[] EchConfigContents(byte[]? extensionBodies = null)
    {
        extensionBodies ??= [];
        byte[] publicName = "public.example"u8.ToArray();
        var contents = new byte[1 + 2 + 2 + 32 + 2 + 4 + 1 + 1 + publicName.Length + 2 + extensionBodies.Length];
        int at = 0;
        contents[at++] = 0x21;                    // config_id
        contents[at++] = 0x00;                    // kem_id 0x0020 (DHKEM(X25519, HKDF-SHA256))
        contents[at++] = 0x20;
        contents[at++] = 0x00;                    // public_key<1..2^16-1>
        contents[at++] = 32;
        for (int i = 0; i < 32; i++)
        {
            contents[at++] = (byte)(i + 1);
        }

        contents[at++] = 0x00;                    // cipher_suites<4..2^16-4>
        contents[at++] = 0x04;
        contents[at++] = 0x00;                    // kdf_id 0x0001 (HKDF-SHA256)
        contents[at++] = 0x01;
        contents[at++] = 0x00;                    // aead_id 0x0001 (AES-128-GCM)
        contents[at++] = 0x01;
        contents[at++] = 0x00;                    // maximum_name_length
        contents[at++] = (byte)publicName.Length; // public_name<1..255>
        publicName.CopyTo(contents, at);
        at += publicName.Length;
        contents[at++] = (byte)(extensionBodies.Length >> 8);  // extensions<0..2^16-1>
        contents[at++] = (byte)extensionBodies.Length;
        extensionBodies.CopyTo(contents, at);
        return contents;
    }

    private static byte[] CertificateBody()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        byte[] der = certificate.RawData;
        var entry = new byte[3 + der.Length + 2];
        entry[0] = (byte)(der.Length >> 16);
        entry[1] = (byte)(der.Length >> 8);
        entry[2] = (byte)der.Length;
        der.CopyTo(entry, 3);
        var body = new byte[1 + 3 + entry.Length];
        body[1] = (byte)(entry.Length >> 16);
        body[2] = (byte)(entry.Length >> 8);
        body[3] = (byte)entry.Length;
        entry.CopyTo(body, 4);
        return body;
    }

    private static byte[] BrotliCompress(byte[] plain)
    {
        var buffer = new byte[plain.Length + 128];
        Assert.IsTrue(BrotliEncoder.TryCompress(plain, buffer, out int written));
        return buffer.AsSpan(0, written).ToArray();
    }

    private static bool ContainsExtension(byte[] record, ushort type)
    {
        ReadOnlySpan<byte> hello = record.AsSpan(5);
        TlsReader finder = new(hello);
        if (!finder.TryReadUInt8(out _) || !finder.TryReadVector24(out ReadOnlySpan<byte> body))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt16(out _) || !reader.TryReadBytes(32, out _))
        {
            return false;
        }

        return reader.TryReadVector8(out _)
            && reader.TryReadVector16(out _)
            && reader.TryReadVector8(out _)
            && reader.TryReadVector16(out ReadOnlySpan<byte> extensions)
            && ListsExtension(extensions, type);
    }

    private static bool ListsExtension(ReadOnlySpan<byte> extensions, ushort type)
    {
        TlsReader reader = new(extensions);
        while (reader.TryReadUInt16(out ushort found) && reader.TryReadVector16(out _))
        {
            if (found == type)
            {
                return true;
            }
        }

        return false;
    }
}
