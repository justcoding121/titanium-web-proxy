#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     HTTP/3 through <see cref="ProxyServer.UseManagedQuicStack" />. The client and the origin stay on
///     <see cref="System.Net.Quic" />. The proxy's QUIC is the managed stack in both directions.
/// </summary>
[TestClass]
public class ManagedHttp3ProxyTests
{
    private static readonly string[] StreamedChunks = ["chunk1", "chunk2", "chunk3"];

    private static void RequireQuic()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
    }

    private static ProxyServer CreateManagedProxy(ProxyEndPoint endPoint, bool forceHttp3Upstream)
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

        if (forceHttp3Upstream && endPoint is TransparentQuicProxyEndPoint quicEndPoint)
        {
            quicEndPoint.BeforeQuicAuthenticate += async (_, args) =>
            {
                args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
                await Task.CompletedTask;
            };
        }

        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return proxy;
    }

    [TestMethod]
    public async Task SequentialSyntheticGets_AreNotSerializedBehindAckDelay()
    {
        RequireQuic();

        var originHits = 0;
        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(_ =>
        {
            Interlocked.Increment(ref originHits);
            return Task.FromResult(new QuicHttp3Response(200, "should-not-run"));
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = origin.Port
        };
        using var proxy = CreateManagedProxy(quicEp, forceHttp3Upstream: true);
        proxy.BeforeRequest += (_, args) =>
        {
            args.Ok("ok");
            return Task.CompletedTask;
        };

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");
        const int requests = 30;
        var clock = Stopwatch.StartNew();
        var samples = new double[requests];
        for (var i = 0; i < requests; i++)
        {
            var started = clock.Elapsed.TotalMilliseconds;
            var response = await client.SendAsync("GET", $"localhost:{origin.Port}", "/seq");
            samples[i] = clock.Elapsed.TotalMilliseconds - started;
            Assert.AreEqual(200, response.StatusCode);
        }

        Array.Sort(samples);
        var elapsed = clock.Elapsed.TotalMilliseconds;
        Assert.AreEqual(0, originHits);
        // One request per MaxAckDelay would be 30 * 25 ms. The connection must not serialize behind that timer.
        // Assert on the median per-request latency so a single CI pause cannot fail the test.
        Assert.IsTrue(
            samples[requests / 2] < 10,
            $"sequential HTTP/3 median={samples[requests / 2]:0.00} ms took {elapsed:0.00} ms min={samples[0]:0.00} max={samples[^1]:0.00}");
    }

    [TestMethod]
    public async Task SequentialHttpClientGetsOnOneConnection_AreNotSerializedBehindATimer()
    {
        RequireQuic();

        // No platform origin. BeforeRequest answers, and a platform QuicListener is what this host refuses.
        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = 9
        };
        using var proxy = CreateManagedProxy(quicEp, forceHttp3Upstream: true);
        proxy.BeforeRequest += (_, args) =>
        {
            args.Ok("ok");
            return Task.CompletedTask;
        };

        // One MsQuic connection. The managed client above does not fill the window the same way, so it never
        // hits a timer that cancels a receive which already holds the next request.
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            EnableMultipleHttp3Connections = false,
            SslOptions =
            {
                RemoteCertificateValidationCallback = static (_, cert, _, errors) =>
                    TestCertificateAuthority.Validate(cert, errors)
            }
        };
        using var client = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version30,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        const int requests = 64;
        var url = $"https://localhost:{quicEp.Port}/seq";
        using (var warmup = await client.GetAsync(url))
        {
            Assert.AreEqual(HttpStatusCode.OK, warmup.StatusCode);
            Assert.AreEqual(HttpVersion.Version30, warmup.Version);
        }

        var clock = Stopwatch.StartNew();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var samples = new double[requests];
        var slowAt = 0;
        var completed = 0;
        HttpStatusCode? status = null;
        Version? version = null;
        try
        {
            for (var i = 0; i < requests; i++)
            {
                var started = clock.Elapsed.TotalMilliseconds;
                using var response = await client.GetAsync(url, limit.Token);
                samples[i] = clock.Elapsed.TotalMilliseconds - started;
                if (samples[i] > samples[slowAt])
                {
                    slowAt = i;
                }

                status ??= response.StatusCode;
                version ??= response.Version;
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                completed++;
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"completed {completed} of {requests} in {clock.Elapsed.TotalMilliseconds:0.00} ms before the deadline");
        }

        Array.Sort(samples);
        var elapsed = clock.Elapsed.TotalMilliseconds;
        // One request per MaxAckDelay would be 64 * 25 ms. A lost acknowledgement stalls the rest of the burst.
        // Assert on the median per-request latency so a single CI pause cannot fail the test.
        Assert.IsTrue(
            samples[requests / 2] < 10,
            $"sequential HTTP/3 median={samples[requests / 2]:0.00} ms took {elapsed:0.00} ms version={version} status={status} min={samples[0]:0.00} max={samples[^1]:0.00} slowAt={slowAt}");
    }

    [TestMethod]
    public async Task Inbound_ClientHttp3_SyntheticResponse_DoesNotOpenOrigin()
    {
        RequireQuic();

        var originHits = 0;
        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(_ =>
        {
            Interlocked.Increment(ref originHits);
            return Task.FromResult(new QuicHttp3Response(200, "should-not-run"));
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = origin.Port
        };
        using var proxy = CreateManagedProxy(quicEp, forceHttp3Upstream: true);
        proxy.BeforeRequest += (_, args) =>
        {
            args.Ok("managed-inbound");
            return Task.CompletedTask;
        };

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");
        var response = await client.SendAsync("GET", $"localhost:{origin.Port}", "/inbound");

        Assert.AreEqual(200, response.StatusCode);
        Assert.AreEqual("managed-inbound", response.TextBody);
        Assert.AreEqual(0, originHits);
    }

    [TestMethod]
    public async Task Outbound_Http11Client_ToManagedHttp3Origin()
    {
        RequireQuic();

        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(req =>
        {
            Assert.AreEqual("GET", req.Method);
            Assert.AreEqual("/outbound", req.Path);
            return Task.FromResult(new QuicHttp3Response(200, "managed-outbound"));
        });

        var explicitEp = new ExplicitProxyEndPoint(IPAddress.Loopback, 0);
        using var proxy = CreateManagedProxy(explicitEp, forceHttp3Upstream: false);
        proxy.BeforeRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };

        using var client = TestHelper.GetHttpClient(explicitEp.Port);
        var response = await client.GetAsync($"https://localhost:{origin.Port}/outbound");
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("managed-outbound", body);
        Assert.IsTrue(origin.AcceptedConnectionCount >= 1);
    }

    [TestMethod]
    public async Task Http3ToHttp3_GetRoundTrip()
    {
        RequireQuic();

        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(req =>
        {
            Assert.AreEqual("GET", req.Method);
            Assert.AreEqual("/hello", req.Path);
            return Task.FromResult(new QuicHttp3Response(200, "h3-ok"));
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = origin.Port
        };
        using var proxy = CreateManagedProxy(quicEp, forceHttp3Upstream: true);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");

        var response = await client.SendAsync("GET", $"localhost:{origin.Port}", "/hello");

        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("h3-ok", response.TextBody);
        Assert.IsTrue(origin.AcceptedConnectionCount >= 1);
    }

    [TestMethod]
    public async Task LargeBody_256KiB_RoundTrips()
    {
        RequireQuic();

        var payload = new byte[256 * 1024];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i % 251);
        byte[]? seen = null;

        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(req =>
        {
            seen = req.Body;
            return Task.FromResult(new QuicHttp3Response(200, $"len={req.Body.Length}", payload));
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = origin.Port
        };
        using var proxy = CreateManagedProxy(quicEp, forceHttp3Upstream: true);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");

        var response = await client.SendAsync("POST", $"localhost:{origin.Port}", "/bulk", payload);

        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual(payload.Length, response.Body.Length);
        CollectionAssert.AreEqual(payload, seen);
        CollectionAssert.AreEqual(payload, response.Body);
    }

    [TestMethod]
    public async Task Streaming_RespondStreaming_ReachesTheClient()
    {
        RequireQuic();

        var originHits = 0;
        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(_ =>
        {
            Interlocked.Increment(ref originHits);
            return Task.FromResult(new QuicHttp3Response(200, "should-not-run"));
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = origin.Port
        };
        using var proxy = CreateManagedProxy(quicEp, forceHttp3Upstream: true);
        proxy.BeforeRequest += (_, e) =>
        {
            var response = new Response
            {
                StatusCode = 200,
                StatusDescription = "OK",
                HttpVersion = e.HttpClient.Request.HttpVersion
            };
            e.RespondStreaming(response, async (stream, ct) =>
            {
                foreach (var part in StreamedChunks)
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(part), ct);
            });
            return Task.CompletedTask;
        };

        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");
        var response = await client.SendAsync("GET", $"localhost:{origin.Port}", "/stream");

        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("chunk1chunk2chunk3", response.TextBody);
        Assert.AreEqual(0, originHits);
    }

    [TestMethod]
    public async Task Cancellation_ClientToken_EndsTheRequest()
    {
        RequireQuic();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return new QuicHttp3Response(200, "late");
        });

        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "localhost",
            ForwardPort = origin.Port
        };
        using var proxy = CreateManagedProxy(quicEp, forceHttp3Upstream: true);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, quicEp.Port), "localhost");

        using var cancel = new CancellationTokenSource();
        Task<QuicHttp3Response> send = client.SendAsync(
            "GET", $"localhost:{origin.Port}", "/cancel", cancellationToken: cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await send);
        release.TrySetResult();
    }
}

#pragma warning restore TWP001
#pragma warning restore CA1416
