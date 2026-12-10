using System;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// Handshake against live TLS 1.2 origins. Stays quiet unless TITANIUM_TLS_LIVE=1,
/// so an offline run of the suite does not open a socket.
/// </summary>
[TestClass]
public sealed class Tls12LiveOriginTests
{
    [TestMethod]
    [TestCategory("Live")]
    [DataRow("ib.adnxs.com")]
    [DataRow("insight.adsrvr.org")]
    [DataRow("match.adsrvr.org")]
    public async Task ChromeProfileCompletesTls12(string host)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("TITANIUM_TLS_LIVE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, 443);
        await using var tls = new TlsStream(tcp.GetStream(), new TlsStreamOptions
        {
            FingerprintProfile = TlsFingerprintProfiles.Chrome,
            AllowManagedStackUnderFips = true,
        });
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ApplicationProtocols = [SslApplicationProtocol.Http11],
            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        });

        Assert.AreEqual(SslProtocols.Tls12, tls.SslProtocol);
        byte[] request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n");
        await tls.WriteAsync(request);
        var buffer = new byte[2048];
        int got = 0;
        while (got < 12)
        {
            int count = await tls.ReadAsync(buffer.AsMemory(got));
            Assert.IsTrue(count > 0, host);
            got += count;
        }

        string status = Encoding.ASCII.GetString(buffer, 0, Math.Min(got, 12));
        Assert.IsTrue(status.StartsWith("HTTP/1.", StringComparison.Ordinal), host + " " + tls.NegotiatedCipherSuite + " " + status);
        Console.WriteLine(host + " protocol=" + tls.SslProtocol + " cipher=" + tls.NegotiatedCipherSuite + " status=" + status);
    }
}
