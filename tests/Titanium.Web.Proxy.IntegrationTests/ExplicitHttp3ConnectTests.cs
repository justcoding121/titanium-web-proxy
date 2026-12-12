#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Explicit HTTP/3: dual-listen and UDP-only lifecycle, proxy identity certificate,
///     classic CONNECT decryption, and opaque TCP relay.
/// </summary>
[TestClass]
public class ExplicitHttp3ConnectTests
{
    private static void RequireQuic()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
    }

    private static ProxyServer CreateProxy(
        ExplicitProxyEndPoint endPoint,
        X509Certificate2 identity,
        Action<ProxyServer>? configure = null)
    {
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttp2 = false,
            EnableHttpsSvcbDnsDiscovery = false
        };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };
        endPoint.GenericCertificate = identity;
        configure?.Invoke(proxy);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return proxy;
    }

    [TestMethod]
    public async Task EnableHttp3_DualListensTcpAndUdp_AndPresentsTheProxyIdentityCertificate()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false) { EnableHttp3 = true };
        using var proxy = CreateProxy(endPoint, identity);
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);

        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, endPoint.Port);
            Assert.IsTrue(tcp.Connected);
        }

        X509Certificate2? presented = null;
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port),
            "other.example",
            (_, cert, _, _) =>
            {
                if (cert != null)
                    presented = new X509Certificate2(cert);
                return true;
            });

        Assert.IsNotNull(presented);
        Assert.AreEqual(identity.Thumbprint, presented.Thumbprint);
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    [TestMethod]
    public async Task ExplicitQuic_ListensOnUdpOnly()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        var endPoint = new ExplicitQuicProxyEndPoint(IPAddress.Loopback, 0, false);
        using var proxy = CreateProxy(endPoint, identity);

        await Assert.ThrowsExceptionAsync<SocketException>(async () =>
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, endPoint.Port);
        });

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        Assert.IsNotNull(client);
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    [TestMethod]
    public async Task ClassicConnect_DecryptSsl_RunsBeforeRequestAndBeforeResponse()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        using var origin = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        origin.HandleRequest(async context =>
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("origin-ok");
        });

        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true) { EnableHttp3 = true };
        var requests = 0;
        var responses = 0;
        using var proxy = CreateProxy(endPoint, identity);
        proxy.BeforeRequest += async (_, _) =>
        {
            Interlocked.Increment(ref requests);
            await Task.CompletedTask;
        };
        proxy.BeforeResponse += async (_, _) =>
        {
            Interlocked.Increment(ref responses);
            await Task.CompletedTask;
        };

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"localhost:{origin.HttpsListeningPort}");
        Assert.AreEqual(200, tunnel.Status);

        await using var payload = tunnel.OpenPayload();
        using var ssl = new SslStream(payload, leaveInnerStreamOpen: true, (_, cert, _, errors) =>
            cert != null && TestCertificateAuthority.Validate(cert, errors));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 }
        });

        var request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        await ssl.WriteAsync(request);
        await ssl.FlushAsync();
        var body = await ReadAsciiAsync(ssl);
        Assert.IsTrue(body.Contains("origin-ok", StringComparison.Ordinal), body);
        Assert.AreEqual(1, requests);
        Assert.AreEqual(1, responses);
        Assert.IsTrue(proxy.CertificateManager.CachedCertificateCount >= 1);
    }

    [TestMethod]
    public async Task ClassicConnect_DecryptSslFalse_RelaysTcpAndSkipsRequestEvents()
    {
        RequireQuic();
        await AssertOpaqueRelayAsync(decryptOnEndpoint: false, excludeInEvent: false);
    }

    [TestMethod]
    public async Task ClassicConnect_ExcludedByBeforeTunnelConnectRequest_RelaysWithoutMinting()
    {
        RequireQuic();
        await AssertOpaqueRelayAsync(decryptOnEndpoint: true, excludeInEvent: true);
    }

    /// <summary>
    ///     Bug class: explicit HTTP/3 CONNECT ignores proxy authentication and opens the origin.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ClassicConnect_ProxyAuthReject_Returns407WithProxyAuthenticate()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        using var origin = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        var reached = false;
        origin.HandleRequest(async context =>
        {
            reached = true;
            await context.Response.WriteAsync("must-not-reach");
        });

        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true) { EnableHttp3 = true };
        using var proxy = CreateProxy(endPoint, identity, p =>
            p.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(false));

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync(
            $"localhost:{origin.HttpsListeningPort}",
            extraHeaders: [("x-connect-marker", "1")]);

        Assert.AreEqual(407, tunnel.Status);
        Assert.IsTrue(
            tunnel.Headers.Any(h => h.Name.Equals("proxy-authenticate", StringComparison.OrdinalIgnoreCase)),
            "407 must advertise proxy-authenticate.");
        Assert.IsFalse(reached, "A rejected CONNECT must not open the origin.");
    }

    /// <summary>
    ///     Bug class: BeforeTunnelConnectRequest DenyConnect still returns 200 and relays.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ClassicConnect_DenyConnect_Returns403()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true) { EnableHttp3 = true };
        endPoint.BeforeTunnelConnectRequest += (_, args) =>
        {
            args.DenyConnect = true;
            return Task.CompletedTask;
        };
        using var proxy = CreateProxy(endPoint, identity);

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync("localhost:443");
        Assert.AreEqual(403, tunnel.Status);
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    /// <summary>
    ///     Bug class: a CONNECT authority that is not host or host:port is accepted.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ClassicConnect_EmptyAuthority_IsRejected()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true) { EnableHttp3 = true };
        using var proxy = CreateProxy(endPoint, identity);

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await Assert.ThrowsExceptionAsync<QuicException>(
            () => client.OpenClassicConnectAsync(":"));
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    /// <summary>
    ///     Bug class: a failed pre-200 dial still answers 200 and then stalls the client.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ClassicConnect_PredialToClosedPort_Returns502()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false) { EnableHttp3 = true };
        endPoint.BeforeTunnelConnectRequest += (_, args) =>
        {
            args.EstablishServerConnectionBeforeResponse = true;
            return Task.CompletedTask;
        };
        using var proxy = CreateProxy(endPoint, identity);

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"127.0.0.1:{closedPort}");
        Assert.AreEqual(502, tunnel.Status);
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    /// <summary>
    ///     Bug class: a learned decrypt bypass still terminates TLS and mints a leaf.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ClassicConnect_LearnedBypass_RelaysWithoutMinting()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        using var echo = new EchoServer();
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true) { EnableHttp3 = true };
        using var proxy = CreateProxy(endPoint, identity, p =>
        {
            p.EnableDecryptFailureBypass = true;
            Assert.IsTrue(p.ForceDecryptFailureBypass("127.0.0.1"));
        });

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"127.0.0.1:{echo.Port}");
        Assert.AreEqual(200, tunnel.Status);
        await using var payload = tunnel.OpenPayload();
        await payload.WriteAsync(Encoding.ASCII.GetBytes("ping"));
        var received = await ReadExactAsync(payload, 4);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(received));
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    /// <summary>
    ///     Bug class: a DATA frame larger than the relay buffer drops the tail instead of keeping it.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task OpaqueRelay_LargeDataFrame_RoundTripsEveryByte()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        var payload = new byte[20_000];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i % 251);

        using var echo = new EchoServer(payload.Length);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false) { EnableHttp3 = true };
        using var proxy = CreateProxy(endPoint, identity);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"127.0.0.1:{echo.Port}");
        Assert.AreEqual(200, tunnel.Status);
        await using var stream = tunnel.OpenPayload();
        await stream.WriteAsync(payload);
        var received = await ReadExactAsync(stream, payload.Length);
        CollectionAssert.AreEqual(payload, received);
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    /// <summary>
    ///     Bug class: an HTTP/2 client inside explicit HTTP/3 CONNECT is treated as HTTP/1.1
    ///     and the origin never sees the request.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ClassicConnect_Http2Client_ToHttp11Origin_Returns200()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        using var origin = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        origin.HandleRequest(async context =>
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("origin-ok");
        });

        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true) { EnableHttp3 = true };
        endPoint.BeforeTunnelConnectRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        using var proxy = CreateProxy(endPoint, identity, p => p.EnableHttp2 = true);

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"localhost:{origin.HttpsListeningPort}");
        Assert.AreEqual(200, tunnel.Status);

        await using var payload = tunnel.OpenPayload();
        using var ssl = new SslStream(payload, leaveInnerStreamOpen: true, (_, cert, _, errors) =>
            cert != null && TestCertificateAuthority.Validate(cert, errors));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http2 },
        });
        Assert.AreEqual(SslApplicationProtocol.Http2, ssl.NegotiatedApplicationProtocol);

        await ssl.WriteAsync(Http2Helper.ConnectionPreface);
        var h2 = new Http2RawFrame.Connection(ssl);
        await h2.SendInitialSettingsAsync();
        var headers = h2.EncodeHeaders(
            new[]
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", "localhost"),
                (":path", "/"),
            },
            Array.Empty<(string, string)>());
        await h2.WriteHeaderBlockAsync(1, headers, true);
        var (_, responseHeaders, _) = await h2.ReadHeaderBlockAsync();
        Assert.AreEqual("200", responseHeaders.Single(h => h.Name == ":status").Value);
        Assert.IsTrue(proxy.CertificateManager.CachedCertificateCount >= 1);
    }

    /// <summary>
    ///     Bug class: an explicit HTTP/3 listener with no pinned identity certificate fails the handshake
    ///     instead of minting one for <see cref="ExplicitProxyEndPoint.GenericCertificateName"/>.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ExplicitHttp3_WithoutPinnedIdentity_PresentsACertificateForTheGenericName()
    {
        RequireQuic();
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            EnableHttp3 = true,
            GenericCertificateName = "proxy.example",
        };
        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttp2 = false,
            EnableHttpsSvcbDnsDiscovery = false,
        };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        try
        {
            X509Certificate2? presented = null;
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, endPoint.Port),
                "proxy.example",
                (_, cert, _, _) =>
                {
                    if (cert != null)
                        presented = new X509Certificate2(cert);
                    return true;
                });
            Assert.IsNotNull(presented);
            Assert.AreNotEqual(TestCertificateAuthority.ServerCertificate.Thumbprint, presented.Thumbprint);
            Assert.IsTrue(proxy.CertificateManager.CachedCertificateCount >= 1);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    /// <summary>
    ///     Bug class: pre-200 dial on a decrypting CONNECT keeps the probe socket and then fails the inner TLS.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ClassicConnect_PredialThenDecrypt_ReachesOrigin()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        using var origin = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        origin.HandleRequest(async context =>
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("origin-ok");
        });

        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true) { EnableHttp3 = true };
        endPoint.BeforeTunnelConnectRequest += (_, args) =>
        {
            args.EstablishServerConnectionBeforeResponse = true;
            return Task.CompletedTask;
        };
        using var proxy = CreateProxy(endPoint, identity);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"localhost:{origin.HttpsListeningPort}");
        Assert.AreEqual(200, tunnel.Status);

        await using var payload = tunnel.OpenPayload();
        using var ssl = new SslStream(payload, leaveInnerStreamOpen: true, (_, cert, _, errors) =>
            cert != null && TestCertificateAuthority.Validate(cert, errors));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
        });
        var request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        await ssl.WriteAsync(request);
        await ssl.FlushAsync();
        var body = await ReadAsciiAsync(ssl);
        Assert.IsTrue(body.Contains("origin-ok", StringComparison.Ordinal), body);
    }

    /// <summary>
    ///     Bug class: a successful pre-200 dial on an opaque CONNECT is discarded and the relay opens a second socket.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task OpaqueRelay_PredialSuccess_ReusesTheProbeConnection()
    {
        RequireQuic();
        var identity = TestCertificateAuthority.ServerCertificate;
        using var echo = new EchoServer();
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false) { EnableHttp3 = true };
        endPoint.BeforeTunnelConnectRequest += (_, args) =>
        {
            args.EstablishServerConnectionBeforeResponse = true;
            return Task.CompletedTask;
        };
        using var proxy = CreateProxy(endPoint, identity);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"127.0.0.1:{echo.Port}");
        Assert.AreEqual(200, tunnel.Status);
        await using var payload = tunnel.OpenPayload();
        await payload.WriteAsync(Encoding.ASCII.GetBytes("ping"));
        var received = await ReadExactAsync(payload, 4);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(received));
        Assert.AreEqual(0, proxy.CertificateManager.CachedCertificateCount);
    }

    private static async Task AssertOpaqueRelayAsync(bool decryptOnEndpoint, bool excludeInEvent)
    {
        var identity = TestCertificateAuthority.ServerCertificate;
        using var echo = new EchoServer();
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptOnEndpoint) { EnableHttp3 = true };
        if (excludeInEvent)
        {
            endPoint.BeforeTunnelConnectRequest += async (_, args) =>
            {
                args.DecryptSsl = false;
                await Task.CompletedTask;
            };
        }

        var requests = 0;
        using var proxy = CreateProxy(endPoint, identity);
        proxy.BeforeRequest += async (_, _) =>
        {
            Interlocked.Increment(ref requests);
            await Task.CompletedTask;
        };

        var before = proxy.CertificateManager.CachedCertificateCount;
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, endPoint.Port), "localhost");
        await using var tunnel = await client.OpenClassicConnectAsync($"127.0.0.1:{echo.Port}");
        Assert.AreEqual(200, tunnel.Status, "CONNECT did not return 200");

        await using var payload = tunnel.OpenPayload();
        await payload.WriteAsync(Encoding.ASCII.GetBytes("ping"));
        await payload.FlushAsync();
        var received = await ReadExactAsync(payload, 4);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(received));
        Assert.AreEqual(0, requests);
        Assert.AreEqual(before, proxy.CertificateManager.CachedCertificateCount);
    }

    private static async Task<string> ReadAsciiAsync(SslStream stream)
    {
        var buffer = new byte[1024];
        var builder = new StringBuilder();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (builder.Length < 4096 && !builder.ToString().Contains("origin-ok", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, cts.Token);
            if (read == 0)
                break;
            builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return builder.ToString();
    }

    private static async Task<byte[]> ReadExactAsync(System.IO.Stream stream, int count)
    {
        var buffer = new byte[count];
        var filled = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (filled < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(filled), cts.Token);
            if (read == 0)
                break;
            filled += read;
        }

        return buffer[..filled];
    }

    private sealed class EchoServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly int echoBytes;

        public EchoServer(int echoBytes = 4)
        {
            this.echoBytes = echoBytes;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                await using var stream = client.GetStream();
                var buffer = new byte[echoBytes];
                var filled = 0;
                while (filled < echoBytes)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(filled), cts.Token);
                    if (read == 0)
                        break;
                    filled += read;
                }

                if (filled > 0)
                    await stream.WriteAsync(buffer.AsMemory(0, filled), cts.Token);
                await Task.Delay(Timeout.Infinite, cts.Token);
            }
            catch (Exception)
            {
                // Listener stopped.
            }
        }
    }
}
