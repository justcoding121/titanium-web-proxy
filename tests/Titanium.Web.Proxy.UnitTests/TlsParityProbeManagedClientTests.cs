using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class TlsParityProbeManagedClientTests
{
    private const string ManagedCipher = "TLS_AES_128_GCM_SHA256";

    [TestMethod]
    public async Task ProbeAsync_WhenManagedClientTlsIsOn_RecordsManagedAes128Cipher()
    {
        var previous = Environment.GetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable);
        var sidecar = Path.Combine(Path.GetTempPath(), "twp-tls-parity-" + Guid.NewGuid().ToString("N") + ".tsv");
        using var certificate = CreateCertificate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, "managed");
            TlsParityProbe.SetSidecarPath(sidecar);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = ServeOnceAsync(listener, certificate);
            await TlsParityProbe.ProbeAsync("managed-h2", new Uri($"https://127.0.0.1:{port}/"),
                new Version(2, 0), HttpVersionPolicy.RequestVersionExact, explicitProxyUrl: null,
                measuredWithBombardier: false, tls12: false, CancellationToken.None);
            await server;

            var lines = File.ReadAllLines(sidecar);
            Assert.AreEqual(2, lines.Length, "sidecar must hold the header and one arm row");
            var fields = lines[1].Split('\t');
            Assert.AreEqual("managed-h2", fields[0]);
            Assert.AreEqual(SslProtocols.Tls13.ToString(), fields[1]);
            Assert.AreEqual(ManagedCipher, fields[2],
                "managed client TLS offers only AES-128-GCM, so a server that prefers AES-256-GCM selects AES-128-GCM");
            Assert.AreEqual("h2", fields[3]);
        }
        finally
        {
            listener.Stop();
            Environment.SetEnvironmentVariable(EmbeddedLoadGenerator.ClientTlsEnvironmentVariable, previous);
            try
            {
                File.Delete(sidecar);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task ServeOnceAsync(TcpListener listener, X509Certificate2 certificate)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var server = new TlsStream(client.GetStream(), leaveInnerStreamOpen: true,
            new TlsStreamOptions
            {
                CipherSuites =
                [
                    (ushort)TlsCipherSuite.TLS_AES_256_GCM_SHA384,
                    (ushort)TlsCipherSuite.TLS_AES_128_GCM_SHA256
                ]
            });
        await server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = SslProtocols.Tls13,
            ApplicationProtocols = [SslApplicationProtocol.Http2]
        });
        Assert.IsTrue(server.IsAuthenticated);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }
}
