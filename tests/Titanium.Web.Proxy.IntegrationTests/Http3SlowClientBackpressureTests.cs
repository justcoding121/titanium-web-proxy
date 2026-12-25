#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
/// Reverse HTTP/3 to an HTTP/1.1 origin: a slow client must still receive every byte, and an origin
/// close while the client is behind must end the request.
/// </summary>
[TestClass]
[DoNotParallelize]
public class Http3SlowClientBackpressureTests
{
    private static void RequireQuic()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
    }

    private static ProxyServer CreateManagedProxy(TransparentProxyEndPoint endPoint)
    {
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
            UseManagedQuicStack = true,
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
        return proxy;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SlowHttp3Client_ReceivesEveryOriginByte()
    {
        RequireQuic();
        var payload = new byte[4 * 1024 * 1024];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;

        using var origin = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        origin.HandleRequest(async context =>
        {
            context.Response.ContentLength = payload.Length;
            await context.Response.Body.WriteAsync(payload);
        });

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = new Uri(origin.ListeningHttpUrl).Port,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            return Task.CompletedTask;
        };

        using var proxy = CreateManagedProxy(endPoint);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        var response = await client.SendAsync("GET", "localhost", "/bulk");
        Assert.AreEqual(200, response.StatusCode);
        CollectionAssert.AreEqual(payload, response.Body);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginClose_WhileClientIsBehind_EndsTheRequest()
    {
        RequireQuic();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var originPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var originDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var stream = accepted.GetStream();
                var buffer = new byte[1024];
                var seen = 0;
                while (seen < 4)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(seen, buffer.Length - seen));
                    if (n == 0)
                        break;
                    seen += n;
                    if (Encoding.ASCII.GetString(buffer, 0, seen).Contains("\r\n\r\n"))
                        break;
                }

                var header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 8388608\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header);
                var chunk = new byte[64 * 1024];
                await stream.WriteAsync(chunk);
                accepted.Close();
            }
            finally
            {
                originDone.TrySetResult();
            }
        });

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            return Task.CompletedTask;
        };

        using var proxy = CreateManagedProxy(endPoint);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                var response = await client.SendAsync("GET", "localhost", "/cut", cancellationToken: cancel.Token);
                Assert.IsTrue(response.Body.Length < 8 * 1024 * 1024, "the truncated origin did not deliver a full body");
            }
            catch (Exception ex) when (ex is QuicException or OperationCanceledException or InvalidOperationException)
            {
                // The origin close ends the relay. The wait must not hang.
            }

            await originDone.Task.WaitAsync(cancel.Token);
        }
        finally
        {
            listener.Stop();
        }
    }
}
