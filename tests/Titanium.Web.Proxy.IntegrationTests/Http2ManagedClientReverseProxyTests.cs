using System;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Net.Http;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
public sealed class Http2ManagedClientReverseProxyTests
{
    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ManagedTlsClientGetsHttp2ResponseFromReverseProxy()
    {
        string? originScheme = null;
        using var testSuite = new TestSuite();
        var origin = testSuite.GetServer();
        origin.HandleRequest(context =>
        {
            originScheme = context.Request.Scheme;
            return context.Response.WriteAsync("managed-h2-ok");
        });

        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            SupportedSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ViaHeaderPseudonym = string.Empty
        };
        proxy.Logging.Enabled = false;
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };

        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "localhost",
            ForwardPort = origin.HttpsListeningPort,
            GenericCertificateName = "localhost"
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();

        using var handler = new TitaniumHttpHandler
        {
            AllowManagedStackUnderFips = true,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://localhost:" + endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("managed-h2-ok", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(2, response.Version.Major);
        Assert.AreEqual("https", originScheme);
    }
}
