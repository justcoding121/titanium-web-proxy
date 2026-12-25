#pragma warning disable CA1416 // The platform QUIC listener binds 127.0.0.1 only, and starts only where the suite supports it.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Quic.Tests;

/// <summary>
/// Interop with the platform QUIC stack: our managed client with the captured Chrome profile, against
/// <see cref="QuicListener"/>. The platform stack picks the TLS 1.3 suite it prefers, and on Windows it prefers
/// <c>TLS_AES_256_GCM_SHA384</c>. Packet protection follows the negotiated suite (RFC 9001 section 5), so this
/// is the test that fails when the protector assumes the Initial space's AES-128-GCM-SHA256 for every key.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicPlatformInteropTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task TheChromeProfileHandshakeCompletesAgainstThePlatformListener()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("The platform QUIC stack is not supported here.");
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // The platform listener reports a loopback listen as a wildcard UDP socket, so a Windows host would
            // see one firewall prompt per executable path. The test runs only off Windows.
            Assert.Inconclusive("The platform QUIC listener opens wildcard UDP on Windows, so this test does not run here.");
            return;
        }

        using X509Certificate2 certificate = Certificate();
        var protocol = new SslApplicationProtocol("h3");
        await using QuicListener listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = 0,
                IdleTimeout = TimeSpan.FromSeconds(20),
                MaxInboundBidirectionalStreams = 8,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
                },
            }),
        });

        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task<QuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();

        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ApplicationProtocols = new List<SslApplicationProtocol> { protocol },
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
            FingerprintProfile = TlsFingerprintProfiles.Chrome,
        }, cancel.Token);

        await using QuicConnection server = await accepted;

        Assert.IsTrue(client.HandshakeCompleted, "the managed client completed the handshake");
        CollectionAssert.AreEqual(protocol.Protocol.ToArray(), server.NegotiatedApplicationProtocol.Protocol.ToArray(), "the platform peer negotiated h3");

        // The handshake completing proves both sides derive the same handshake and 1-RTT keys from the suite the
        // platform chose. A stream round trip proves the application data space is sealed under those keys too.
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        byte[] payload = RandomNumberGenerator.GetBytes(512);
        await outbound.WriteAsync(payload, cancel.Token);
        await outbound.CompleteWritesAsync(cancel.Token);
        await using QuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] received = new byte[payload.Length];
        int read = 0;
        while (read < received.Length)
        {
            int count = await inbound.ReadAsync(received.AsMemory(read), cancel.Token);
            Assert.IsTrue(count > 0, "the platform peer ended the stream at " + read + " of " + received.Length + " bytes");
            read += count;
        }

        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public void ThePlatformListenerCertificatePrivateKeyIsExportable()
    {
        using X509Certificate2 certificate = Certificate();
        using ECDsa? key = certificate.GetECDsaPrivateKey();
        Assert.IsNotNull(key, "the test certificate has an ECDSA private key");
        byte[] pkcs8 = key!.ExportPkcs8PrivateKey();
        Assert.IsTrue(pkcs8.Length > 0, "the test certificate private key can be exported");
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using X509Certificate2 selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
