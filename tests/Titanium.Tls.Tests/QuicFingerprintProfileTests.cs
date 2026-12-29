using System;
using System.Buffers;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

/// <summary>
/// A fingerprint profile over <see cref="TlsEngine.DatagramTransport"/>. The hello is a QUIC ClientHello:
/// raw handshake bytes with no TLS record, an empty legacy session id (RFC 9001 section 8.4), TLS 1.3 only,
/// <c>quic_transport_parameters</c>, the caller's ALPN, and no ALPS.
/// </summary>
[TestClass]
public sealed class QuicFingerprintProfileTests
{
    private static readonly byte[] ClientTransportParameters = [0x01, 0x02, 0x03, 0x04, 0x05];
    private static readonly byte[] ServerTransportParameters = [0x0A, 0x0B, 0x0C];
    private static readonly string[] H3Alpn = ["h3"];

    [TestMethod]
    public void AProfileHelloOverADatagramIsRawHandshakeWithAnEmptySessionId()
    {
        using var client = DatagramClient();
        var output = new TlsOutput();
        client.AdvanceDatagram([], output);
        Assert.AreEqual(TlsEngineState.WaitServerHelloOrHrr, client.State);

        byte[] hello = HelloBytes(output);
        // The first bytes are the ClientHello handshake header, not a TLS record header.
        Assert.AreEqual((byte)HandshakeType.ClientHello, hello[0]);

        ClientHelloView view = ReadHello(hello);
        Assert.AreEqual(0, view.SessionId.Length, "the legacy session id is empty (RFC 9001 section 8.4)");
        Assert.AreEqual((ushort)0x0303, view.LegacyVersion);
    }

    [TestMethod]
    public void AProfileHelloOverADatagramOffersTls13OnlyAndTheCallersAlpn()
    {
        using var client = DatagramClient();
        var output = new TlsOutput();
        client.AdvanceDatagram([], output);
        ClientHelloView view = ReadHello(HelloBytes(output));

        // supported_versions body: a one-byte list length, then the versions.
        ReadOnlySpan<byte> versionsBody = FindExtension(view, ExtensionType.SupportedVersions).Body;
        List<ushort> versions = JaHello.ReadList16(versionsBody[1..]);
        Assert.IsFalse(versions.Contains(0x0303), "TLS 1.2 is not offered over QUIC");
        Assert.IsTrue(versions.Contains(0x0304));

        List<ushort> ciphers = JaHello.ReadList16(view.CipherSuites);
        CollectionAssert.AreEquivalent(new List<ushort> { 0x1301, 0x1302, 0x1303 }, ciphers, "only TLS 1.3 suites");

        string[] alpn = Alpn(view);
        CollectionAssert.AreEqual(H3Alpn, alpn);

        // ALPS is an HTTP/2 settings exchange, so the datagram hello must not carry it.
        Assert.IsFalse(Has(view, ExtensionType.ApplicationSettings));
        Assert.IsFalse(Has(view, ExtensionType.ApplicationSettingsLegacy));

        // The two Milestone 1 extensions still travel: ECH GREASE and compress_certificate.
        Assert.IsTrue(Has(view, ExtensionType.EncryptedClientHello));
        Assert.IsTrue(Has(view, ExtensionType.CompressCertificate));
    }

    [TestMethod]
    public void AProfileHelloOverADatagramCarriesTheLocalTransportParameters()
    {
        using var client = DatagramClient();
        var output = new TlsOutput();
        client.AdvanceDatagram([], output);
        ClientHelloView view = ReadHello(HelloBytes(output));
        FoundExtension found = FindExtension(view, ExtensionType.QuicTransportParameters);
        Assert.IsTrue(found.Present, "quic_transport_parameters is required in a QUIC ClientHello");
        CollectionAssert.AreEqual(ClientTransportParameters, found.Body);
    }

    [TestMethod]
    public void AHelloRetryKeepsTheTransportParametersAndTheEmptySessionId()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = DatagramClient();
        using var server = new TlsEngine(TlsRole.Server) { DatagramTransport = true, LocalTransportParameters = ServerTransportParameters };
        var output = new TlsOutput();
        client.AdvanceDatagram([], output);
        server.AdvanceDatagram(OutputBytes(output), output);
        Assert.AreEqual(TlsEngineState.WaitClientHelloDecision, server.State, Describe(server));

        server.Resume(_ => new TlsServerSelection { Certificate = certificate, Groups = [NamedGroup.Secp256r1] }, output);
        client.AdvanceDatagram(OutputBytes(output), output);
        Assert.AreEqual(TlsEngineState.WaitServerHelloOrHrr, client.State, Describe(client));

        byte[] second = HelloBytes(output);
        ClientHelloView view = ReadHello(second);
        Assert.AreEqual(0, view.SessionId.Length, "the retry answers with the same empty legacy session id");
        FoundExtension transport = FindExtension(view, ExtensionType.QuicTransportParameters);
        Assert.IsTrue(transport.Present);
        CollectionAssert.AreEqual(ClientTransportParameters, transport.Body, "the retry repeats the transport parameters");
    }

    [TestMethod]
    public void AProfileHelloOverADatagramFinishesTheHandshake()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = DatagramClient();
        using var server = new TlsEngine(TlsRole.Server) { DatagramTransport = true, LocalTransportParameters = ServerTransportParameters };
        var output = new TlsOutput();
        client.AdvanceDatagram([], output);
        for (int round = 0; round < 8; round++)
        {
            AdvanceLevels(server, output);
            Assert.AreNotEqual(TlsEngineState.Closed, server.State, "the server closed: " + Describe(server));
            if (server.State == TlsEngineState.WaitClientHelloDecision)
            {
                server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
            }

            AdvanceLevels(client, output);
            Assert.AreNotEqual(TlsEngineState.Closed, client.State, "the client closed: " + Describe(client));
            if (client.State == TlsEngineState.WaitCertificateDecision)
            {
                client.Resume(true, output);
            }

            if (client.State == TlsEngineState.Connected && server.State == TlsEngineState.Connected)
            {
                break;
            }
        }

        Assert.AreEqual(TlsEngineState.Connected, client.State, Describe(client));
        Assert.AreEqual(TlsEngineState.Connected, server.State, Describe(server));
    }

    /// <summary>
    /// Feeds one engine the other side's flight one QUIC crypto level at a time. Each level is its own
    /// CRYPTO stream, so the Initial-level handshake bytes are delivered before the Handshake-level bytes.
    /// </summary>
    private static void AdvanceLevels(TlsEngine receiver, TlsOutput output)
    {
        byte[] initial = LevelBytes(output, 0);
        byte[] handshake = LevelBytes(output, 2);
        byte[] oneRtt = LevelBytes(output, 3);
        foreach (byte[] bytes in new[] { initial, handshake, oneRtt })
        {
            if (bytes.Length > 0)
            {
                receiver.AdvanceDatagram(bytes, output);
                if (receiver.State == TlsEngineState.Closed)
                {
                    return;
                }
            }
        }
    }

    private static byte[] LevelBytes(TlsOutput output, int level)
    {
        var all = new List<byte>();
        for (int i = 0; i < output.SegmentCount; i++)
        {
            (int segmentLevel, int offset, int length) = output.Segment(i);
            if (segmentLevel == level)
            {
                all.AddRange(output.Bytes.Slice(offset, length).ToArray());
            }
        }

        return all.ToArray();
    }

    [TestMethod]
    public void AStreamHelloWithoutTheContextFieldIsUnchanged()
    {
        // The profile still writes a TLS record when the context carries no transport parameters.
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { FingerprintProfile = TlsFingerprintProfiles.Chrome };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] record = output.Bytes.ToArray();
        Assert.AreEqual((byte)22, record[0], "a stream hello still starts with the handshake record type");
        Assert.AreEqual(32, record[5 + 38], "a stream hello keeps its 32-byte legacy session id");
    }

    [TestMethod]
    public void AProfileHelloThatStopsAfterTheCipherSuitesIsRefused()
    {
        // The engine reads the offered cipher list out of the profile's own hello. A hello that ends right
        // after the list has no compression method, so the flight is refused rather than half-remembered.
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            DatagramTransport = true,
            LocalTransportParameters = ClientTransportParameters,
            FingerprintProfile = new TruncatedProfile(),
        };
        var output = new TlsOutput();
        client.AdvanceDatagram([], output);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(80, client.LastLocalAlert, "internal_error");
    }

    private sealed class TruncatedProfile : TlsFingerprintProfile
    {
        public override void BuildClientHello(ClientHelloContext context, System.Buffers.IBufferWriter<byte> destination)
        {
            // A raw QUIC ClientHello that ends right after its cipher suite vector: handshake header, legacy
            // version, random, an empty session id, two cipher suites, and no compression method.
            var hello = new byte[45];
            hello[0] = (byte)HandshakeType.ClientHello;
            hello[3] = (byte)(hello.Length - 4);
            hello[4] = 0x03;
            hello[5] = 0x03;
            hello[38] = 0;
            hello[39] = 0;
            hello[40] = 4;
            hello[41] = 0x13;
            hello[42] = 0x01;
            hello[43] = 0x13;
            hello[44] = 0x02;
            destination.Write(hello);
        }
    }

    [DataTestMethod]
    [DataRow(0, DisplayName = "the declared length does not match the bytes")]
    [DataRow(1, DisplayName = "the legacy session id is not empty over a datagram")]
    [DataRow(2, DisplayName = "the hello is not a ClientHello")]
    public void AMalformedDatagramProfileHelloIsRefused(int shape)
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            DatagramTransport = true,
            LocalTransportParameters = ClientTransportParameters,
            FingerprintProfile = new MalformedProfile((MalformedShape)shape),
        };
        var output = new TlsOutput();
        client.AdvanceDatagram([], output);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        Assert.AreEqual(80, client.LastLocalAlert, "internal_error");
    }

    private enum MalformedShape
    {
        /// <summary>The handshake header declares a different body length than the flight carries.</summary>
        LengthMismatch = 0,

        /// <summary>RFC 9001 section 8.4 asks for an empty legacy session id; one byte is not accepted.</summary>
        NonEmptySessionId = 1,

        /// <summary>The flight does not start with a ClientHello at all.</summary>
        WrongMessageType = 2,
    }

    private sealed class MalformedProfile : TlsFingerprintProfile
    {
        private readonly MalformedShape _shape;

        internal MalformedProfile(MalformedShape shape) => _shape = shape;

        public override void BuildClientHello(ClientHelloContext context, System.Buffers.IBufferWriter<byte> destination)
        {
            var hello = new byte[45];
            hello[0] = _shape == MalformedShape.WrongMessageType ? (byte)HandshakeType.Finished : (byte)HandshakeType.ClientHello;
            hello[3] = _shape == MalformedShape.LengthMismatch ? (byte)(hello.Length - 5) : (byte)(hello.Length - 4);
            hello[4] = 0x03;
            hello[5] = 0x03;
            hello[38] = _shape == MalformedShape.NonEmptySessionId ? (byte)1 : (byte)0;
            hello[40] = 4;
            hello[41] = 0x13;
            hello[42] = 0x01;
            hello[43] = 0x13;
            hello[44] = 0x02;
            destination.Write(hello);
        }
    }

    private static TlsEngine DatagramClient() =>
        new(TlsRole.Client, serverName: "localhost")
        {
            DatagramTransport = true,
            LocalTransportParameters = ClientTransportParameters,
            ApplicationProtocols = ["h3"],
            FingerprintProfile = TlsFingerprintProfiles.Chrome,
        };

    // The alert the engine recorded is the only way to tell a refused hello from a pending one in a message.
    private static string Describe(TlsEngine engine) =>
        "state=" + engine.State + ", alert=" + engine.LastLocalAlert;

    private static byte[] HelloBytes(TlsOutput output)
    {
        byte[] bytes = OutputBytes(output);
        Assert.IsTrue(bytes.Length > 5, "the engine produced no hello");
        Assert.AreEqual(0, output.Segment(0).Level, "the ClientHello travels at the Initial level");
        return bytes;
    }

    private static byte[] OutputBytes(TlsOutput output)
    {
        var all = new List<byte>();
        for (int i = 0; i < output.SegmentCount; i++)
        {
            (_, int offset, int length) = output.Segment(i);
            all.AddRange(output.Bytes.Slice(offset, length).ToArray());
        }

        return all.ToArray();
    }

    private static ClientHelloView ReadHello(ReadOnlySpan<byte> handshake)
    {
        Assert.IsTrue(HandshakeMessages.TryReadClientHello(handshake, out ClientHelloView view, out HandshakeAlert alert), alert.ToString());
        return view;
    }

    private readonly struct FoundExtension
    {
        internal FoundExtension(bool present, ReadOnlySpan<byte> body)
        {
            Present = present;
            Body = body.ToArray();
        }

        internal bool Present { get; }

        internal byte[] Body { get; }
    }

    private static FoundExtension FindExtension(ClientHelloView view, ushort wanted)
    {
        var reader = new TlsReader(view.Extensions);
        while (reader.TryReadUInt16(out ushort type) && reader.TryReadVector16(out ReadOnlySpan<byte> body))
        {
            if (type == wanted)
            {
                return new FoundExtension(true, body);
            }
        }

        return new FoundExtension(false, default);
    }

    private static bool Has(ClientHelloView view, ushort wanted) => FindExtension(view, wanted).Present;

    private static string[] Alpn(ClientHelloView view)
    {
        FoundExtension alpn = FindExtension(view, ExtensionType.ApplicationLayerProtocolNegotiation);
        if (!alpn.Present || alpn.Body.Length < 2)
        {
            return [];
        }

        var protocols = new List<string>();
        int end = 2 + ((alpn.Body[0] << 8) | alpn.Body[1]);
        for (int at = 2; at < end && at < alpn.Body.Length;)
        {
            int length = alpn.Body[at];
            protocols.Add(System.Text.Encoding.ASCII.GetString(alpn.Body, at + 1, length));
            at += 1 + length;
        }

        return protocols.ToArray();
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
