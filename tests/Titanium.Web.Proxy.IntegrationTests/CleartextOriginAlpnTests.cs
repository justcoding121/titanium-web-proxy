using System;
using System.Linq;
using System.Net.Http;
using System.Security.Authentication;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Bug class: a TLS-terminating <c>forwardHost</c> listener whose origin leg is cleartext could
///     still end up advertising <c>h2</c> to the client. Auto mode proves HTTP/2 by TLS ALPN only, so
///     probing a cleartext origin's port over TLS can never succeed; the probe ran anyway, and when it
///     lost the ServerHello race the listener offered <c>h2</c> speculatively and then answered with
///     HTTP/1 bytes on the same connection. A conforming client reports exactly that as
///     <c>PROTOCOL_ERROR</c> ("Remote peer returned unexpected data while we expected SETTINGS frame"),
///     which is what made the shipped-CLI H2 reverse arm measure zero.
/// </summary>
[TestClass]
public class CleartextOriginAlpnTests
{
    private static TestServer sharedServer = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        sharedServer = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
    }

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void Cleanup() => sharedServer?.Dispose();

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task CleartextForwardHost_DoesNotOfferH2_AndServesTheRequest()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        server.HandleRequest(async context =>
        {
            context.Response.StatusCode = 200;
            await context.Response.WriteAsync("cleartext-origin-ok");
        });

        var proxy = testSuite.GetReverseProxy();
        proxy.EnableHttp2 = true;
        proxy.SupportedSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;

        var endpoint = proxy.ProxyEndPoints.OfType<TransparentProxyEndPoint>().First();
        endpoint.ForwardHost = "127.0.0.1";
        endpoint.ForwardPort = server.HttpListeningPort;
        // The classic TLS-terminate -> cleartext-origin shape. No UpstreamHttpProtocol override, so
        // the connection takes the Auto path that used to speculate h2.
        endpoint.ForwardCleartext = true;

        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = static (_, _, _, _) => true,
            SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        };
        // Offer h2 and accept a downgrade: the listener must choose http/1.1 rather than promise h2.
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15),
            DefaultRequestVersion = System.Net.HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };

        using var response = await client.GetAsync($"https://127.0.0.1:{proxy.ProxyEndPoints[0].Port}/");
        Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode,
            "a cleartext forwardHost origin must still serve the request");
        Assert.AreEqual("cleartext-origin-ok", await response.Content.ReadAsStringAsync());
        // The ALPN the listener actually negotiated must match the protocol it will speak.
        Assert.AreEqual(System.Net.HttpVersion.Version11, response.Version,
            "the listener must not answer an h2 ALPN with HTTP/1 bytes; it must negotiate http/1.1");
    }
}
