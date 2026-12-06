#pragma warning disable CA1416 // The platform listener starts only off Windows, and only when TITANIUM_QUIC_PLATFORM_LISTENER is 1.
#pragma warning disable TWP001

using System;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Net.Http;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
public sealed class HandlerHttp3ProxyTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task Http3GetReachesTheProxyListener()
    {
        if (!PlatformListenerAllowed())
        {
            return;
        }

        using TestServer origin = new(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        origin.HandleRequest(static context => context.Response.WriteAsync("proxy-h3-ok"));
        int forwardPort = new Uri(origin.ListeningHttpUrl).Port;
        using ProxyServer proxy = StartProxy(forwardPort, out int port);
        using HttpResponseMessage response = await SendAsync(port, HttpMethod.Get, content: null);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("proxy-h3-ok", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(3, response.Version.Major);
        Assert.IsNotNull(proxy);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task Http3PostReachesTheProxyListener()
    {
        if (!PlatformListenerAllowed())
        {
            return;
        }

        using TestServer origin = new(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        origin.HandleRequest(async context =>
        {
            string body = await new System.IO.StreamReader(context.Request.Body).ReadToEndAsync();
            await context.Response.WriteAsync(body);
        });
        int forwardPort = new Uri(origin.ListeningHttpUrl).Port;
        using ProxyServer proxy = StartProxy(forwardPort, out int port);
        using HttpResponseMessage response = await SendAsync(port, HttpMethod.Post, new StringContent("payload"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("payload", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(3, response.Version.Major);
        Assert.IsNotNull(proxy);
    }

    private static bool PlatformListenerAllowed()
    {
        // QuicListener opens a wildcard UDP socket. This PC must not start it.
        return !OperatingSystem.IsWindows()
            && string.Equals(Environment.GetEnvironmentVariable("TITANIUM_QUIC_PLATFORM_LISTENER"), "1", StringComparison.Ordinal)
            && QuicListener.IsSupported;
    }

    private static ProxyServer StartProxy(int forwardPort, out int port)
    {
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = forwardPort,
            ForwardCleartext = true,
            GenericCertificateName = "127.0.0.1",
            MaxInboundBidirectionalStreams = 100,
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            return Task.CompletedTask;
        };
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
        };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        port = endPoint.Port;
        Assert.AreNotEqual(0, port);
        Assert.IsFalse(port is 8000 or 8866 or 9080 or 9464);
        return proxy;
    }

    private static async Task<HttpResponseMessage> SendAsync(int port, HttpMethod method, HttpContent? content)
    {
        var handler = new TitaniumHttpHandler
        {
            AllowManagedStackUnderFips = true,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(method, "https://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = content,
        };
        return await client.SendAsync(request);
    }
}
