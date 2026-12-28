using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class ScaleLoadGeneratorIdleTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task MixedConnections_IdleTlsConnections_AreNotReportedAsDropped()
    {
        using var cert = CreateCert();
        await using var origin = await PlainOrigin.Start();
        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            UseManagedTlsStack = true,
            IgnoreServerCertificateErrors = true,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            var options = new LoadRequestOptions
            {
                Target = new Uri($"https://127.0.0.1:{endpoint.Port}/"),
                Workload = WorkloadOptions.ForScaleMixed(idleConnections: 8, activeWorkers: 1),
            };

            var result = await EmbeddedLoadGenerator.RunAsync(options, concurrency: 1,
                duration: TimeSpan.FromMilliseconds(400), CancellationToken.None);

            Assert.AreEqual(0, result.Errors, $"idle TLS connections must stay alive; generator={result.Generator}");
            Assert.IsTrue(result.Ok > 0, "the active worker must complete requests");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IdleConnection_ReportsClosedPeerAsDead()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var connection = await ScaleLoadGenerator.IdleConnection.OpenAsync(
                new Uri($"http://127.0.0.1:{port}/"), CancellationToken.None);
            using var server = await listener.AcceptTcpClientAsync();
            server.Close();

            Assert.IsFalse(await connection.IsAliveAsync(CancellationToken.None));
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IdleConnection_ReportsPendingBytesAsAlive()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var connection = await ScaleLoadGenerator.IdleConnection.OpenAsync(
                new Uri($"http://127.0.0.1:{port}/"), CancellationToken.None);
            using var server = await listener.AcceptTcpClientAsync();
            await server.GetStream().WriteAsync(new byte[] { 1 });
            await server.GetStream().FlushAsync();

            Assert.IsTrue(await connection.IsAliveAsync(CancellationToken.None));
        }
        finally
        {
            listener.Stop();
        }
    }

    private static X509Certificate2 CreateCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(2));
        byte[] pfx = created.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }

    private sealed class PlainOrigin : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;

        private PlainOrigin(TcpListener listener)
        {
            this.listener = listener;
            loop = Task.Run(() => AcceptAsync(stop.Token));
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public static Task<PlainOrigin> Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new PlainOrigin(listener));
        }

        private async Task AcceptAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(client, cancellationToken), CancellationToken.None);
            }
        }

        private static async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: keep-alive\r\n\r\nok");
                    var pending = new MemoryStream();
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var read = await stream.ReadAsync(buffer, cancellationToken);
                        if (read == 0)
                            return;
                        pending.Write(buffer, 0, read);
                        var bytes = pending.ToArray();
                        if (EndOfHeaders(bytes) < 0)
                            continue;
                        pending.SetLength(0);
                        await stream.WriteAsync(response, cancellationToken);
                        await stream.FlushAsync(cancellationToken);
                    }
                }
                catch
                {
                    // The test only cares about the idle connections staying open.
                }
            }
        }

        private static int EndOfHeaders(byte[] bytes)
        {
            for (var i = 0; i + 3 < bytes.Length; i++)
            {
                if (bytes[i] == (byte)'\r' && bytes[i + 1] == (byte)'\n'
                    && bytes[i + 2] == (byte)'\r' && bytes[i + 3] == (byte)'\n')
                    return i;
            }
            return -1;
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            await loop;
            stop.Dispose();
        }
    }
}
