#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.TestKit.Shared;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Cross-version HTTP/3 bridge acceptance tests (H1↔H3, H3→H1).
/// </summary>
[TestClass]
public class Http3BridgeTests
{
    private static void RequireQuic()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
    }

    [TestMethod]
    public async Task Http11Client_ForcedHttp3Origin_DeliversResponse()
    {
        RequireQuic();

        await using var reservedOrigin = QuicOriginWithTcpReservation.Start();
        var origin = reservedOrigin.Origin;
        origin.HandleRequest(req =>
        {
            Assert.AreEqual("GET", req.Method);
            return Task.FromResult(new QuicHttp3Response(200, "h1-to-h3"));
        });

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;
        proxy.BeforeRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };

        using var client = testSuite.GetClient(proxy);
        // A cold QUIC/HTTP3 handshake can transiently stall; retry a bounded number of times with a
        // short per-attempt timeout rather than letting one slow handshake consume the default 100s.
        client.Timeout = TimeSpan.FromSeconds(20);
        var (response, body) = await GetWithRetryAsync(client, $"https://localhost:{origin.Port}/via-h3");
        using (response)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("h1-to-h3", body);
            Assert.AreEqual(new Version(1, 1), response.Version);
        }

        Assert.IsTrue(origin.AcceptedConnectionCount >= 1);
    }

    private static async Task<(HttpResponseMessage Response, string Body)> GetWithRetryAsync(
        HttpClient client, string url, int maxAttempts = 3)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await client.GetAsync(url);
                var body = await response.Content.ReadAsStringAsync();
                return (response, body);
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is TaskCanceledException or HttpRequestException)
            {
                // Transient QUIC/HTTP3 handshake stall; retry with a fresh request.
                response?.Dispose();
            }
        }
    }

    private static (QuicHttp3OriginServer Origin, TcpListener V6, TcpListener V4) StartOriginWithTcpReservation()
    {
        const int maxAttempts = LoopbackPortPair.DefaultMaxAttempts;
        Exception? lastFailure = null;
        var tried = new HashSet<int>();
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            TcpListener? v6 = null;
            TcpListener? v4 = null;
            QuicHttp3OriginServer? origin = null;
            try
            {
                int port;
                if (attempt == 0)
                {
                    // TCP picks the port so it never lands in a Windows excluded port range
                    // (Hyper-V / WinNAT), which rejects both TCP and UDP with WSAEACCES.
                    v6 = new TcpListener(IPAddress.IPv6Loopback, 0);
                    v6.Start();
                    port = ((IPEndPoint)v6.LocalEndpoint).Port;
                    tried.Add(port);
                }
                else
                {
                    port = NextUntriedLoopbackPort(tried);
                    v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                    v6.Start();
                }

                v4 = new TcpListener(IPAddress.Loopback, port);
                v4.Start();
                origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate, port);
                return (origin, v6, v4);
            }
            catch (Exception ex) when (QuicHttp3OriginServer.IsRetryableBindFailure(ex))
            {
                lastFailure = ex;
                ReleaseBindAttempt(origin, v6, v4);
            }
            catch
            {
                ReleaseBindAttempt(origin, v6, v4);
                throw;
            }
        }

        throw new AssertFailedException(
            $"Could not bind TCP and QUIC on the same loopback port after {maxAttempts} attempts." +
            (lastFailure is null ? string.Empty : $" Last error: {lastFailure.GetType().Name}: {lastFailure.Message}"));
    }

    private static int NextUntriedLoopbackPort(HashSet<int> tried)
    {
        while (true)
        {
            var port = Random.Shared.Next(LoopbackPortPair.DynamicPortFloor, LoopbackPortPair.DynamicPortCeiling + 1);
            if (tried.Add(port))
                return port;
        }
    }

    private static void ReleaseBindAttempt(QuicHttp3OriginServer? origin, TcpListener? v6, TcpListener? v4)
    {
        origin?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        v4?.Stop();
        v6?.Stop();
    }

    [TestMethod]
    public async Task Http11Client_ForcedHttp3Origin_PostBodyRoundTrips()
    {
        RequireQuic();

        var payload = Encoding.UTF8.GetBytes("bridge-post-body");
        byte[]? seen = null;

        await using var reservedOrigin = QuicOriginWithTcpReservation.Start();
        var origin = reservedOrigin.Origin;
        origin.HandleRequest(req =>
        {
            seen = req.Body;
            return Task.FromResult(new QuicHttp3Response(200, $"got={req.Body.Length}"));
        });

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;
        proxy.BeforeRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };

        using var client = testSuite.GetClient(proxy);
        using var content = new ByteArrayContent(payload);
        var response = await client.PostAsync($"https://localhost:{origin.Port}/post", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual($"got={payload.Length}", body);
        CollectionAssert.AreEqual(payload, seen);
    }

    [TestMethod]
    public async Task Http3Client_ForcedHttp11Origin_UsesTcpFallback()
    {
        RequireQuic();

        using var testSuite = new TestSuite();
        var server = testSuite.GetServer();
        server.HandleRequest(async ctx =>
        {
            await ctx.Response.WriteAsync("h3-to-h1");
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = server.HttpsListeningPort
        };
        quicEp.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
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
        proxy.AddEndPoint(quicEp);
        proxy.Start();

        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");

            // Authority must include the origin HTTPS port — H3→TCP uses RequestUri, not ForwardPort.
            var response = await client.SendAsync("GET", $"localhost:{server.HttpsListeningPort}", "/tcp");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("h3-to-h1", response.TextBody);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    public async Task Http3Client_ForcedHttp11Origin_NoopHandlers_UsesMitmLiteFinish()
    {
        RequireQuic();

        using var testSuite = new TestSuite();
        var server = testSuite.GetServer();
        server.HandleRequest(async ctx =>
        {
            await ctx.Response.WriteAsync("h3-to-h1-mitm");
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = server.HttpsListeningPort
        };
        quicEp.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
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

        var beforeReq = 0;
        var beforeResp = 0;
        proxy.BeforeRequest += (_, _) =>
        {
            System.Threading.Interlocked.Increment(ref beforeReq);
            return Task.CompletedTask;
        };
        proxy.BeforeResponse += (_, _) =>
        {
            System.Threading.Interlocked.Increment(ref beforeResp);
            return Task.CompletedTask;
        };

        proxy.AddEndPoint(quicEp);
        proxy.Start();

        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");

            var response = await client.SendAsync("GET", $"localhost:{server.HttpsListeningPort}", "/tcp");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("h3-to-h1-mitm", response.TextBody);
            Assert.AreEqual(1, beforeReq);
            Assert.AreEqual(1, beforeResp);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    public async Task Http3Client_ForcedHttp11Origin_AppendOnlyMutation_WithDefaultVia_Succeeds()
    {
        RequireQuic();

        const string trackingHeader = "x-custom-tracking";

        using var testSuite = new TestSuite();
        var server = testSuite.GetServer();
        server.HandleRequest(async ctx =>
        {
            await ctx.Response.WriteAsync("h3-to-h1-append");
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = server.HttpsListeningPort
        };
        quicEp.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
            EnableHttpInterception = true
            // ViaHeaderPseudonym defaults to "titanium-web-proxy" — must not force full QPACK re-encode.
        };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };
        proxy.BeforeRequest += (_, args) =>
        {
            args.HttpClient.Request.Headers.AddHeader(trackingHeader, "1");
            return Task.CompletedTask;
        };
        proxy.BeforeResponse += (_, args) =>
        {
            args.HttpClient.Response.Headers.AddHeader(trackingHeader, "1");
            return Task.CompletedTask;
        };

        proxy.AddEndPoint(quicEp);
        proxy.Start();

        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");

            var response = await client.SendAsync("GET", $"localhost:{server.HttpsListeningPort}", "/tcp");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("h3-to-h1-append", response.TextBody);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    public async Task Http2Client_WarmHttp3Origin_BridgesSuccessfully()
    {
        RequireQuic();

        await using var reservedOrigin = QuicOriginWithTcpReservation.Start();
        var origin = reservedOrigin.Origin;
        origin.HandleRequest(_ => Task.FromResult(new QuicHttp3Response(200, "h2-to-h3")));

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;

        // Seed capability + warm registry so Auto policy routes to H3 without waiting for Alt-Svc.
        var hostAndPort = $"localhost:{origin.Port}";
        proxy.Http3OriginCapabilityCache.Set(hostAndPort, int.MinValue, TimeSpan.FromMinutes(5), targetName: null);
        proxy.Http3WarmOrigins.Mark("localhost", origin.Port);

        proxy.BeforeRequest += (_, args) =>
        {
            // Keep Auto so ResolveHttp3Origin uses the warm capability cache entry.
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Auto;
            return Task.CompletedTask;
        };

        using var client = TestHelper.GetHttp2Client(proxy);
        var response = await client.GetAsync($"https://localhost:{origin.Port}/h2bridge");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("h2-to-h3", body);
        Assert.IsTrue(origin.AcceptedConnectionCount >= 1);
    }

    [TestMethod]
    public async Task Http2Client_ColdForcedHttp3_BridgesToQuicOrigin()
    {
        RequireQuic();

        await using var reservedOrigin = QuicOriginWithTcpReservation.Start();
        var origin = reservedOrigin.Origin;
        origin.HandleRequest(_ => Task.FromResult(new QuicHttp3Response(200, "h2-cold-h3")));

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;

        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        endpoint.BeforeTunnelConnectRequest += (_, e) =>
        {
            // Force H3 at CONNECT so SendHttp2ToHttp3Bridge runs with NullOriginStream (cold path).
            e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            e.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        using var client = TestHelper.GetHttp2Client(proxy);
        var response = await client.GetAsync($"https://localhost:{origin.Port}/cold");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("h2-cold-h3", body);
        Assert.IsTrue(origin.AcceptedConnectionCount >= 1);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Http2Client_ColdForcedHttp3_LargeBody_ExceedsDefaultStreamWindow()
    {
        RequireQuic();

        // Larger than the RFC default 65535-byte stream send window. Synthetic/bridge streams must
        // still apply client stream WINDOW_UPDATE (and reserve credit outside the write lock) or
        // HttpClient stalls once the initial window is exhausted.
        var expectedBody = new string('z', 200_000);
        await using var reservedOrigin = QuicOriginWithTcpReservation.Start();
        var origin = reservedOrigin.Origin;
        origin.HandleRequest(_ => Task.FromResult(new QuicHttp3Response(200, expectedBody)));

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;

        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        endpoint.BeforeTunnelConnectRequest += (_, e) =>
        {
            e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            e.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        using var client = TestHelper.GetHttp2Client(proxy);
        client.Timeout = TimeSpan.FromSeconds(25);
        var response = await client.GetAsync($"https://localhost:{origin.Port}/large");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual(expectedBody.Length, body.Length);
        Assert.AreEqual(expectedBody, body);
    }

    [TestMethod]
    public async Task Http2Client_ColdH3Miss_FallsBackToTcpWithoutHang()
    {
        RequireQuic();

        using var testSuite = new TestSuite();
        var server = testSuite.GetServer();
        server.HandleRequest(async ctx =>
        {
            await ctx.Response.WriteAsync("cold-tcp-fallback");
        });

        var proxy = testSuite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;

        var endpoint = (ExplicitProxyEndPoint)proxy.ProxyEndPoints[0];
        endpoint.BeforeTunnelConnectRequest += (_, e) =>
        {
            // Enter the cold NullOriginStream H2→H3 bridge at CONNECT time.
            e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            e.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        proxy.BeforeRequest += (_, args) =>
        {
            // Per-stream override: leave the cold bridge but force TCP so !UseH3 must self-fallback
            // instead of writing into NullOriginStream (which would hang the client).
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            return Task.CompletedTask;
        };

        using var client = TestHelper.GetHttp2Client(proxy);
        var response = await client.GetAsync($"https://localhost:{server.HttpsListeningPort}/fallback");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("cold-tcp-fallback", body);
    }

    [TestMethod]
    public async Task Http11Client_ForcedHttp3_UnreachableOrigin_Returns502()
    {
        RequireQuic();

        // Reserve both protocols on the loopback pair so no foreign program can answer.
        using var closed = new ReservedClosedOriginPort();
        var closedPort = closed.Port;

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;
        // Forced H3 uses the full connect budget (no 3s fail-fast). Keep this negative case short.
        proxy.ConnectTimeOutSeconds = 2;
        proxy.BeforeRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };

        using var client = testSuite.GetClient(proxy);
        var response = await client.GetAsync($"https://localhost:{closedPort}/gone");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public void ReservedClosedOriginPort_RetriesWhenCandidateIsUnavailableForUdp()
    {
        using var udpBlocker = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udpBlocker.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var blockedPort = ((IPEndPoint)udpBlocker.LocalEndPoint!).Port;

        var calls = 0;
        using var closed = new ReservedClosedOriginPort(() =>
            Interlocked.Increment(ref calls) == 1
                ? blockedPort
                : Random.Shared.Next(20000, 49152));

        Assert.AreNotEqual(blockedPort, closed.Port, "a UDP-bound candidate must be skipped");
        Assert.IsTrue(closed.Port >= 20000 && closed.Port <= 49151, $"unexpected port {closed.Port}");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Http11Client_ForcedHttp3Origin_IgnoresStalledTcpPrefetch()
    {
        RequireQuic();

        await using var reservedOrigin = QuicOriginWithTcpReservation.Start(holdTcpConnections: true);
        var origin = reservedOrigin.Origin;
        origin.HandleRequest(req =>
        {
            Assert.AreEqual("GET", req.Method);
            return Task.FromResult(new QuicHttp3Response(200, "h1-to-h3-silent-tcp"));
        });

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;
        proxy.ConnectTimeOutSeconds = 1;
        proxy.BeforeRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };

        using var client = testSuite.GetClient(proxy);
        client.Timeout = TimeSpan.FromSeconds(15);
        var response = await client.GetAsync($"https://localhost:{origin.Port}/silent-tcp");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("h1-to-h3-silent-tcp", body);
        Assert.IsTrue(origin.AcceptedConnectionCount >= 1);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Http11Client_ForcedHttp3Origin_UnusedTcpPrefetchFailure_DoesNotFailLaterHttp11Request()
    {
        RequireQuic();

        await using var sharedOrigin = QuicOriginWithTcpFallback.Start();
        var origin = sharedOrigin.Origin;
        origin.HandleRequest(async req =>
        {
            Assert.AreEqual("GET", req.Method);
            await sharedOrigin.FirstTcpResetTask.WaitAsync(TimeSpan.FromSeconds(10));
            return new QuicHttp3Response(200, "first-h3");
        });

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;
        proxy.ConnectTimeOutSeconds = 5;

        var requestIndex = 0;
        long firstClientConnectionId = 0;
        long secondClientConnectionId = 0;
        proxy.BeforeRequest += (_, args) =>
        {
            if (Interlocked.Increment(ref requestIndex) == 1)
            {
                firstClientConnectionId = args.ClientConnectionId;
                args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            }
            else
            {
                secondClientConnectionId = args.ClientConnectionId;
                args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            }

            return Task.CompletedTask;
        };

        using var client = testSuite.GetClient(proxy);
        client.Timeout = TimeSpan.FromSeconds(15);

        using var first = await client.GetAsync($"https://localhost:{origin.Port}/h3-first");
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, firstBody);
        Assert.AreEqual("first-h3", firstBody);

        sharedOrigin.EnableTlsOrigin();

        using var second = await client.GetAsync($"https://localhost:{origin.Port}/tcp-second");
        var secondBody = await second.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode, secondBody);
        Assert.AreEqual("tcp-origin-ok", secondBody);

        Assert.AreEqual(2, Volatile.Read(ref requestIndex));
        Assert.AreNotEqual(0, firstClientConnectionId);
        Assert.AreEqual(firstClientConnectionId, secondClientConnectionId,
            "both requests must use one client connection");
        Assert.IsTrue(sharedOrigin.ResetConnectionCount >= 1,
            "the CONNECT-time TCP prefetch must have been reset before the first answer");
        Assert.AreEqual(1, sharedOrigin.ServedRequestCount);
    }

    private sealed class QuicOriginWithTcpReservation : IAsyncDisposable
    {
        private readonly CancellationTokenSource cts = new();
        private readonly TcpListener[] tcpListeners;
        private readonly bool holdTcpConnections;
        private readonly List<TcpClient> heldTcpClients = new();

        private QuicOriginWithTcpReservation(QuicHttp3OriginServer origin, TcpListener[] tcpListeners,
            bool holdTcpConnections)
        {
            Origin = origin;
            this.tcpListeners = tcpListeners;
            this.holdTcpConnections = holdTcpConnections;
            foreach (var listener in tcpListeners)
                _ = Task.Run(() => RefuseConnectionsAsync(listener));
        }

        internal QuicHttp3OriginServer Origin { get; }

        internal static QuicOriginWithTcpReservation Start(bool holdTcpConnections = false)
        {
            var (origin, v6, v4) = StartOriginWithTcpReservation();
            return new QuicOriginWithTcpReservation(origin, new[] { v6, v4 }, holdTcpConnections);
        }

        private async Task RefuseConnectionsAsync(TcpListener listener)
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    if (holdTcpConnections)
                    {
                        lock (heldTcpClients)
                            heldTcpClients.Add(client);
                    }
                    else
                    {
                        using (client)
                            client.Client.LingerState = new LingerOption(true, 0);
                    }
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            cts.Cancel();
            foreach (var listener in tcpListeners)
                listener.Stop();
            lock (heldTcpClients)
            {
                foreach (var client in heldTcpClients)
                    client.Dispose();
                heldTcpClients.Clear();
            }
            cts.Dispose();
            return Origin.DisposeAsync();
        }
    }

    private sealed class QuicOriginWithTcpFallback : IAsyncDisposable
    {
        private readonly CancellationTokenSource cts = new();
        private readonly TcpListener[] tcpListeners;
        private readonly List<TcpClient> tcpClients = new();
        private readonly TaskCompletionSource firstTcpReset =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool serveTls;
        private int resetConnectionCount;
        private int servedRequestCount;

        private QuicOriginWithTcpFallback(QuicHttp3OriginServer origin, TcpListener[] tcpListeners)
        {
            Origin = origin;
            this.tcpListeners = tcpListeners;
            foreach (var listener in tcpListeners)
                _ = Task.Run(() => AcceptConnectionsAsync(listener));
        }

        internal QuicHttp3OriginServer Origin { get; }

        internal Task FirstTcpResetTask => firstTcpReset.Task;

        internal int ResetConnectionCount => Volatile.Read(ref resetConnectionCount);

        internal int ServedRequestCount => Volatile.Read(ref servedRequestCount);

        internal void EnableTlsOrigin()
        {
            serveTls = true;
        }

        internal static QuicOriginWithTcpFallback Start()
        {
            var (origin, v6, v4) = StartOriginWithTcpReservation();
            return new QuicOriginWithTcpFallback(origin, new[] { v6, v4 });
        }

        private async Task AcceptConnectionsAsync(TcpListener listener)
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    if (!serveTls)
                    {
                        using (client)
                            client.Client.LingerState = new LingerOption(true, 0);
                        Interlocked.Increment(ref resetConnectionCount);
                        firstTcpReset.TrySetResult();
                    }
                    else
                    {
                        lock (tcpClients)
                            tcpClients.Add(client);
                        _ = Task.Run(() => ServeTlsAsync(client));
                    }
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        private async Task ServeTlsAsync(TcpClient tcp)
        {
            try
            {
                using (tcp)
                {
                    await using var ssl = new SslStream(tcp.GetStream(), false);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = TestCertificateAuthority.ServerCertificate,
                        ApplicationProtocols = new() { SslApplicationProtocol.Http11 }
                    }, cts.Token);

                    while (!cts.IsCancellationRequested)
                    {
                        if (!await ReadRequestHeadAsync(ssl))
                            return;

                        Interlocked.Increment(ref servedRequestCount);
                        const string body = "tcp-origin-ok";
                        var response = $"HTTP/1.1 200 OK\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\n" +
                                       $"Content-Type: text/plain\r\n\r\n{body}";
                        await ssl.WriteAsync(Encoding.ASCII.GetBytes(response), cts.Token);
                        await ssl.FlushAsync(cts.Token);
                    }
                }
            }
            catch (Exception)
            {
                // client side closed
            }
        }

        private async Task<bool> ReadRequestHeadAsync(Stream stream)
        {
            var window = 0u;
            var buf = new byte[1];
            while (true)
            {
                if (await stream.ReadAsync(buf, cts.Token) == 0)
                    return false;
                window = (window << 8) | buf[0];
                if (window == 0x0D0A0D0A)
                    return true;
            }
        }

        public ValueTask DisposeAsync()
        {
            cts.Cancel();
            foreach (var listener in tcpListeners)
                listener.Stop();
            lock (tcpClients)
            {
                foreach (var client in tcpClients)
                    client.Dispose();
                tcpClients.Clear();
            }

            cts.Dispose();
            return Origin.DisposeAsync();
        }
    }

    private sealed class ReservedClosedOriginPort : IDisposable
    {
        private const int MinPort = 20000;
        private const int MaxPortExclusive = 49152;
        private readonly TcpListener[] tcpListeners;
        private readonly Socket[] udpSockets;
        private readonly CancellationTokenSource cts = new();

        internal ReservedClosedOriginPort(Func<int>? pickPort = null)
        {
            var nextPort = pickPort ?? (() => Random.Shared.Next(MinPort, MaxPortExclusive));
            for (var attempt = 1; ; attempt++)
            {
                var port = nextPort();
                TcpListener? v6 = null;
                TcpListener? v4 = null;
                Socket? udp6 = null;
                Socket? udp4 = null;
                try
                {
                    v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                    v6.Start();
                    v4 = new TcpListener(IPAddress.Loopback, port);
                    v4.Start();
                    udp6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                    udp6.Bind(new IPEndPoint(IPAddress.IPv6Loopback, port));
                    udp4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    udp4.Bind(new IPEndPoint(IPAddress.Loopback, port));

                    tcpListeners = new[] { v6, v4 };
                    udpSockets = new[] { udp6, udp4 };
                    Port = port;
                    foreach (var listener in tcpListeners)
                        _ = Task.Run(() => RefuseConnectionsAsync(listener));
                    foreach (var socket in udpSockets)
                        _ = Task.Run(() => DrainDatagramsAsync(socket));
                    return;
                }
                catch (Exception ex) when (attempt < 100 && QuicHttp3OriginServer.IsRetryableBindFailure(ex))
                {
                    udp4?.Dispose();
                    udp6?.Dispose();
                    v4?.Stop();
                    v6?.Stop();
                }
                catch
                {
                    udp4?.Dispose();
                    udp6?.Dispose();
                    v4?.Stop();
                    v6?.Stop();
                    throw;
                }
            }
        }

        internal int Port { get; }

        private async Task RefuseConnectionsAsync(TcpListener listener)
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token);
                    client.Client.LingerState = new LingerOption(true, 0);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        private async Task DrainDatagramsAsync(Socket socket)
        {
            var buffer = new byte[2048];
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            foreach (var listener in tcpListeners)
                listener.Stop();
            foreach (var socket in udpSockets)
                socket.Dispose();
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task Http11Client_ForcedHttp3Origin_GzipBody_SurvivesBridgeWithoutCorruption()
    {
        RequireQuic();

        var plain = Encoding.UTF8.GetBytes("gzip-plain");
        byte[] gzipped;
        using (var ms = new System.IO.MemoryStream())
        {
            using (var gzip = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
                gzip.Write(plain);
            gzipped = ms.ToArray();
        }

        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(_ => Task.FromResult(new QuicHttp3Response(
            200, "gzip-plain", gzipped,
            extraHeaders: new List<(string, string)> { ("content-encoding", "gzip") })));

        using var testSuite = new TestSuite();
        var proxy = testSuite.GetProxy();
        proxy.EnableHttp3 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;
        proxy.BeforeRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };

        // AutomaticDecompression exercises the bridge's decompress-then-recompress path:
        // H3OriginBridge decompresses wire bytes so CompressBodyAndUpdateContentLength can
        // safely re-apply Content-Encoding for the H1 client without double-compressing.
        using var handler = new HttpClientHandler
        {
            Proxy = new TestHelper.TestProxy($"http://localhost:{proxy.ProxyEndPoints[0].Port}", false),
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.GZip,
            ServerCertificateCustomValidationCallback =
                (_, certificate, _, errors) => TestCertificateAuthority.Validate(certificate, errors)
        };
        using var client = new HttpClient(handler);
        var response = await client.GetAsync($"https://localhost:{origin.Port}/gzip");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("gzip-plain", body);
    }
}

#pragma warning restore TWP001
#pragma warning restore CA1416
