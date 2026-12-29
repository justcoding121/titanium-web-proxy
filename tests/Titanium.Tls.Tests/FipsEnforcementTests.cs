using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace Titanium.Tls.Tests;

[TestClass]
[DoNotParallelize]
public sealed class FipsEnforcementTests
{
    [TestCleanup]
    public void Cleanup()
    {
        FipsEnvironment.Reset();
        ManagedAesGcm.ResetForTest();
    }

    [TestMethod]
    public void ExplicitFipsPolicyWithChromeProfileOmitsDisallowedAlgorithmsAndUsesPlatformRecordCrypto()
    {
        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            using var engine = new TlsEngine(TlsRole.Client, serverName: "localhost")
            {
                AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly,
                FingerprintProfile = TlsFingerprintProfiles.Chrome,
            };
            var output = new TlsOutput();
            engine.Advance([], out _, output);
            Assert.IsTrue(HandshakeFraming.TryUnwrapHandshakeRecord(output.Bytes, out ReadOnlySpan<byte> payload, out _, out _));
            Assert.IsTrue(HandshakeMessages.TryReadClientHello(payload, out ClientHelloView hello, out _));

            Assert.IsFalse(ContainsPair(hello.CipherSuites, 0x1303), "ChaCha20 must not be offered under FIPS policy");
            Assert.IsFalse(ContainsPair(hello.CipherSuites, 0xC02B), "TLS 1.2 suites must not be offered under FIPS policy");
            Assert.IsFalse(ContainsPair(hello.CipherSuites, 0xCCA9), "TLS 1.2 ChaCha20 suites must not be offered under FIPS policy");
            Assert.IsTrue(ContainsPair(hello.CipherSuites, 0x1301));
            Assert.IsTrue(ContainsPair(hello.CipherSuites, 0x1302));

            ReadOnlySpan<byte> groups = Extension(hello.Extensions, ExtensionType.SupportedGroups);
            Assert.IsFalse(ContainsPair(groups, 0x001D), "X25519 must not be offered under FIPS policy");
            Assert.IsFalse(ContainsPair(groups, 0x11EC), "X25519MLKEM768 must not be offered under FIPS policy");
            Assert.IsTrue(ContainsPair(groups, 0x0017));
            Assert.IsTrue(ContainsPair(groups, 0x0018));

            ReadOnlySpan<byte> versions = Extension(hello.Extensions, ExtensionType.SupportedVersions);
            Assert.IsFalse(ContainsPair(versions, 0x0303), "TLS 1.2 must not be offered under FIPS policy");
            Assert.IsTrue(ContainsPair(versions, 0x0304));

            ReadOnlySpan<byte> signatures = Extension(hello.Extensions, ExtensionType.SignatureAlgorithms);
            Assert.IsTrue(ContainsPair(signatures, 0x0403));
            Assert.IsTrue(ContainsPair(signatures, 0x0804));
            Assert.IsFalse(ContainsPair(signatures, 0x0401), "RSA PKCS#1 must not be offered under FIPS policy");
            Assert.IsFalse(ContainsPair(signatures, 0x0807), "Ed25519 must not be offered under FIPS policy");

            using var aes = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, new byte[16], new byte[12], requireFips: true);
            Assert.IsFalse(aes.UsesManagedAead, "explicit FIPS policy must force the platform AES-GCM path");
            Assert.ThrowsExactly<NotSupportedException>(() =>
                new TlsRecordProtector(TlsAeadSuite.ChaCha20Poly1305, new byte[32], new byte[12], requireFips: true));
        }
        finally
        {
            FipsEnvironment.Reset();
            ManagedAesGcm.ResetForTest();
        }
    }

    [DataTestMethod]
    [DataRow("P256", false)]
    [DataRow("P384", false)]
    [DataRow("P256", true)]
    [DataRow("P384", true)]
    public async Task LoopbackFipsHandshakeRoundTripsData(string curve, bool viaProbe)
    {
        try
        {
            if (viaProbe)
            {
                FipsEnvironment.Use(new EnabledProbe());
            }
            else
            {
                FipsEnvironment.Use(new DisabledProbe());
            }

            ManagedAesGcm.ResetForTest();
            using X509Certificate2 certificate = Certificate(curve == "P384" ? ECCurve.NamedCurves.nistP384 : ECCurve.NamedCurves.nistP256);
            TlsStreamOptions clientOptions = viaProbe
                ? new TlsStreamOptions { AllowManagedStackUnderFips = true }
                : new TlsStreamOptions { AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly };
            TlsStreamOptions serverOptions = viaProbe
                ? new TlsStreamOptions { AllowManagedStackUnderFips = true }
                : new TlsStreamOptions { AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly };

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
                Task server = Task.Run(async () =>
                {
                    using TcpClient accepted = await listener.AcceptTcpClientAsync();
                    await using var stream = new TlsStream(accepted.GetStream(), serverOptions);
                    await stream.AuthenticateAsServerAsync(ServerOptions(certificate));
                    byte[] buffer = new byte[payload.Length];
                    int read = 0;
                    while (read < buffer.Length)
                    {
                        int count = await stream.ReadAsync(buffer.AsMemory(read));
                        Assert.IsTrue(count > 0);
                        read += count;
                    }

                    CollectionAssert.AreEqual(payload, buffer);
                    await stream.WriteAsync(buffer);
                });

                using var tcp = new TcpClient();
                tcp.Connect((IPEndPoint)listener.LocalEndpoint);
                await using var client = new TlsStream(tcp.GetStream(), clientOptions);
                await client.AuthenticateAsClientAsync(ClientOptions());
                Assert.AreEqual(SslProtocols.Tls13, client.SslProtocol);
                Assert.IsTrue(
                    client.NegotiatedCipherSuite is TlsCipherSuite.TLS_AES_128_GCM_SHA256 or TlsCipherSuite.TLS_AES_256_GCM_SHA384,
                    "negotiated " + client.NegotiatedCipherSuite);
                await client.WriteAsync(payload);
                byte[] echoed = new byte[payload.Length];
                int total = 0;
                while (total < echoed.Length)
                {
                    int count = await client.ReadAsync(echoed.AsMemory(total));
                    Assert.IsTrue(count > 0);
                    total += count;
                }

                CollectionAssert.AreEqual(payload, echoed);
                await server;
            }
            finally
            {
                listener.Stop();
            }
        }
        finally
        {
            FipsEnvironment.Reset();
            ManagedAesGcm.ResetForTest();
        }
    }

    [TestMethod]
    public void FipsServerRejectsX25519OnlyClientHello()
    {
        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            ClientHelloTemplate template = Template();
            template.Groups = [new AdvertisedCode(0x001D, implemented: true)];
            template.KeyShares = [new KeyShareSlot(0x001D, 32)];
            using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
            {
                FingerprintProfile = new TemplateFingerprintProfile(template),
            };
            using var server = new TlsEngine(TlsRole.Server) { AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly };
            var output = new TlsOutput();
            client.Advance([], out _, output);
            server.Advance(output.Bytes.ToArray(), out _, output);
            using X509Certificate2 certificate = Certificate(ECCurve.NamedCurves.nistP256);
            server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
            Assert.AreEqual(TlsEngineState.Closed, server.State, "an X25519-only hello must be rejected under FIPS policy");
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void FipsServerRejectsChaCha20OnlyClientHello()
    {
        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            ClientHelloTemplate template = Template();
            template.Ciphers = [new AdvertisedCode(0x1303, implemented: true)];
            template.Groups = [new AdvertisedCode(0x001D, implemented: true), new AdvertisedCode(0x0017, implemented: true)];
            template.KeyShares = [new KeyShareSlot(0x001D, 32)];
            using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
            {
                FingerprintProfile = new TemplateFingerprintProfile(template),
            };
            using var server = new TlsEngine(TlsRole.Server) { AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly };
            var output = new TlsOutput();
            client.Advance([], out _, output);
            server.Advance(output.Bytes.ToArray(), out _, output);
            using X509Certificate2 certificate = Certificate(ECCurve.NamedCurves.nistP256);
            server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
            Assert.AreEqual(TlsEngineState.Closed, server.State, "a ChaCha20-only hello must be rejected under FIPS policy");
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void FipsServerRejectsTls12OnlyClientHello()
    {
        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
            {
                EnabledProtocols = SslProtocols.Tls12,
            };
            using var server = new TlsEngine(TlsRole.Server)
            {
                AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly,
                EnabledProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            };
            var output = new TlsOutput();
            client.Advance([], out _, output);
            server.Advance(output.Bytes.ToArray(), out _, output);
            Assert.AreEqual(TlsEngineState.Closed, server.State, "a TLS 1.2-only hello must be rejected under FIPS policy");
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void FipsServerRejectsEd25519Certificate()
    {
        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            using X509Certificate2 certificate = Ed25519Certificate();
            Assert.AreEqual("1.3.101.112", certificate.PublicKey.Oid.Value, "the test certificate must carry an Ed25519 key");
            using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
            {
                AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly,
            };
            using var server = new TlsEngine(TlsRole.Server) { AlgorithmPolicy = TlsAlgorithmPolicy.FipsApprovedOnly };
            var output = new TlsOutput();
            client.Advance([], out _, output);
            server.Advance(output.Bytes.ToArray(), out _, output);
            server.Resume(_ => new TlsServerSelection { Certificate = certificate }, output);
            Assert.AreEqual(TlsEngineState.Closed, server.State, "an Ed25519 certificate must be rejected under FIPS policy");
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    private static ClientHelloTemplate Template()
    {
        return new ClientHelloTemplate
        {
            Name = "fips-negative",
            Version = "0",
            Order = ExtensionOrderPolicy.Fixed,
            Ciphers = [new AdvertisedCode(0x1301, implemented: true)],
            Groups = [new AdvertisedCode(0x001D, implemented: true)],
            Versions = [new AdvertisedCode(0x0304, implemented: true)],
            SignatureAlgorithms = [new AdvertisedCode(0x0403, implemented: true), new AdvertisedCode(0x0804, implemented: true)],
            KeyShares = [new KeyShareSlot(0x001D, 32)],
            ApplicationProtocols = ["h2"],
            Extensions =
            [
                new ExtensionSpec { Type = ExtensionType.ServerName, Kind = ExtensionKind.ServerName, Implemented = true, Fixed = true },
                new ExtensionSpec { Type = ExtensionType.KeyShare, Kind = ExtensionKind.KeyShare, Implemented = true },
                new ExtensionSpec { Type = ExtensionType.SupportedVersions, Kind = ExtensionKind.Versions, Implemented = true },
                new ExtensionSpec { Type = ExtensionType.SupportedGroups, Kind = ExtensionKind.NamedGroups, Implemented = true },
                new ExtensionSpec { Type = ExtensionType.SignatureAlgorithms, Kind = ExtensionKind.SignatureAlgorithms, Implemented = true },
            ],
        };
    }

    private static bool ContainsPair(ReadOnlySpan<byte> data, ushort value)
    {
        for (int i = 0; i + 1 < data.Length; i++)
        {
            if (((data[i] << 8) | data[i + 1]) == value)
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] Extension(ReadOnlySpan<byte> extensions, ushort type)
    {
        TlsReader reader = new(extensions);
        while (reader.TryReadUInt16(out ushort found) && reader.TryReadVector16(out ReadOnlySpan<byte> body))
        {
            if (found == type)
            {
                return body.ToArray();
            }
        }

        return [];
    }

    private static X509Certificate2 Certificate(ECCurve curve)
    {
        using ECDsa key = ECDsa.Create(curve);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 Ed25519Certificate()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        AsymmetricCipherKeyPair pair = generator.GenerateKeyPair();
        var certificateGenerator = new Org.BouncyCastle.X509.X509V3CertificateGenerator();
        var name = new X509Name("CN=localhost");
        certificateGenerator.SetSerialNumber(BigInteger.One);
        certificateGenerator.SetIssuerDN(name);
        certificateGenerator.SetSubjectDN(name);
        certificateGenerator.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        certificateGenerator.SetNotAfter(DateTime.UtcNow.AddDays(1));
        certificateGenerator.SetPublicKey(pair.Public);
        Org.BouncyCastle.X509.X509Certificate certificate = certificateGenerator.Generate(new Asn1SignatureFactory("Ed25519", pair.Private));
        return X509CertificateLoader.LoadCertificate(certificate.GetEncoded());
    }

    private static SslClientAuthenticationOptions ClientOptions() => new()
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        RemoteCertificateValidationCallback = static (_, _, _, _) => true,
    };

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate) => new()
    {
        ServerCertificate = certificate,
        EnabledSslProtocols = SslProtocols.Tls13,
    };

    private sealed class EnabledProbe : IFipsProbe
    {
        public bool IsWindows => true;

        public bool IsLinux => false;

        public bool IsMacOs => false;

        public int? WindowsEnabled => 1;

        public string? LinuxFile => null;
    }

    private sealed class DisabledProbe : IFipsProbe
    {
        public bool IsWindows => true;

        public bool IsLinux => false;

        public bool IsMacOs => false;

        public int? WindowsEnabled => 0;

        public string? LinuxFile => null;
    }
}
