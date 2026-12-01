using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Diagnostics;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Routing;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Integration coverage for the H1 terminate-lite fast path
///     (<c>ForwardH1TerminateLiteAsync</c> / <c>ForwardH1TerminateSessionLiteAsync</c>).
///     Each test names the bug class it guards. The proxy is configured as a transparent
///     reverse-proxy endpoint with <c>ForwardHost</c> set and <c>ForwardCleartext=true</c>
///     so the client-side uses TLS while the origin-side stays plaintext HTTP/1.1.
/// </summary>
[TestClass]
[DoNotParallelize]
public class H1TerminateLiteIntegrationTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(15);

    // -----------------------------------------------------------------------
    // Rig helpers
    // -----------------------------------------------------------------------

    private static (ProxyServer Proxy, TransparentProxyEndPoint EndPoint) StartProxy(
        int originPort,
        Action<TransparentProxyEndPoint>? configure = null,
        Action<ProxyServer>? configureProxy = null)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };
        configure?.Invoke(endPoint);
        configureProxy?.Invoke(proxy);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return (proxy, endPoint);
    }

    private static HttpClient MakeClient() => new(new HttpClientHandler
    {
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null,
    })
    {
        Timeout = Step,
    };

    // -----------------------------------------------------------------------
    // Minimal raw HTTP/1.1 origin (plain TCP, no TLS)
    // -----------------------------------------------------------------------

    private sealed class Http11Origin : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<Stream, Task> handler;
        private readonly CancellationTokenSource stopping = new();
        private int connections;

        private Http11Origin(TcpListener listener, Func<Stream, Task> handler)
        {
            this.listener = listener;
            this.handler = handler;
            _ = AcceptLoopAsync(stopping.Token);
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public int Connections => Volatile.Read(ref connections);

        public static Http11Origin Start(Func<Stream, Task> handler)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return new Http11Origin(l, handler);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch { return; }

                Interlocked.Increment(ref connections);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try { await handler(client.GetStream()); }
                        catch { /* ignored */ }
                    }
                }, ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stopping.CancelAsync();
            listener.Stop();
            stopping.Dispose();
        }
    }

    /// <summary>Drain HTTP/1.1 request headers by reading bytes until double CRLF.</summary>
    private static async Task DrainRequestAsync(Stream s)
    {
        var window = new byte[4];
        var pos = 0;
        var buf = new byte[1];
        while (true)
        {
            var n = await s.ReadAsync(buf);
            if (n == 0) return;
            window[pos % 4] = buf[0];
            pos++;
            if (pos >= 4)
            {
                // Check last 4 bytes for \r\n\r\n
                var i = (pos - 4) % 4;
                if (window[i % 4] == '\r' && window[(i + 1) % 4] == '\n' &&
                    window[(i + 2) % 4] == '\r' && window[(i + 3) % 4] == '\n')
                    return;
            }
        }
    }

    private static byte[] OkWithBody(string body, bool keepAlive = true, string? extraHeaders = null)
    {
        var bodyBytes = Encoding.ASCII.GetBytes(body);
        var connection = keepAlive ? "keep-alive" : "close";
        return Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            $"Connection: {connection}\r\n" +
            (extraHeaders ?? string.Empty) +
            "\r\n" + body);
    }

    // -----------------------------------------------------------------------
    // Tests
    // -----------------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_SmallBody_CoalesceBuffer_ForwardedAndReturned()
    {
        // Bug class: coalesce buffer path skips the response or sends a wrong Content-Length.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("coalesced-response"));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/coalesce");
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("coalesced-response", await r.Content.ReadAsStringAsync());
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Head_NoBodyExpected_ProxyDoesNotHang()
    {
        // Bug class: HEAD on the lite path attempts to read a body that does not exist and blocks.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            var body = "response-body";
            var resp = $"HTTP/1.1 200 OK\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(resp));
            // Intentionally omit the body bytes — correct for HEAD per RFC.
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var req = new HttpRequestMessage(HttpMethod.Head, $"https://127.0.0.1:{ep.Port}/head");
            var r = await client.SendAsync(req);
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LargeBody_OverCoalesceLimit_StreamedRelay_AllBytesDelivered()
    {
        // Bug class: large body (>64 KiB coalesce threshold) sent through streaming relay
        // corrupts or truncates the payload.
        const int bodySize = 128 * 1024; // 128 KiB, above the 64 KiB coalesce limit
        var payload = new byte[bodySize];
        new Random(42).NextBytes(payload);

        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            var header = $"HTTP/1.1 200 OK\r\nContent-Length: {bodySize}\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(header));
            await s.WriteAsync(payload);
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/large");
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            var received = await r.Content.ReadAsByteArrayAsync();
            CollectionAssert.AreEqual(payload, received);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ChunkedBody_StreamedRelay_AllChunksDelivered()
    {
        // Bug class: chunked Transfer-Encoding body on the lite path is read twice or dropped.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            var header = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(header));
            await s.WriteAsync(Encoding.ASCII.GetBytes("6\r\nhello \r\n"));
            await s.WriteAsync(Encoding.ASCII.GetBytes("5\r\nworld\r\n"));
            await s.WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/chunked");
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("hello world", await r.Content.ReadAsStringAsync());
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginTruncation_ClientDoesNotHang()
    {
        // Bug class: origin closes before declared Content-Length; proxy hangs waiting for
        // bytes that never arrive instead of closing the client connection.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            // Declare 1000 bytes but only send 5
            var header = "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\nConnection: close\r\n\r\nshort";
            await s.WriteAsync(Encoding.ASCII.GetBytes(header));
            // Origin closes without sending the remaining 995 bytes.
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            try
            {
                var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/truncate",
                    HttpCompletionOption.ResponseHeadersRead);
                var body = await r.Content.ReadAsStringAsync();
                Assert.IsTrue(body.Length <= 1000, "Truncated body must not grow beyond declared length.");
            }
            catch (HttpRequestException)
            {
                // Acceptable: the connection was closed mid-response.
            }
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConflictingContentLength_ReturnsBadGateway_NotForwardedToClient()
    {
        // Bug class: origin sends two Content-Length headers with different values (request-smuggling
        // primitive); proxy forwards rather than rejecting with 502 Bad Gateway.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            // Conflicting Content-Length values — RFC 9112 §6.3 requires rejection.
            var resp = "HTTP/1.1 200 OK\r\n" +
                       "Content-Length: 5\r\n" +
                       "Content-Length: 10\r\n" +
                       "Connection: close\r\n\r\n" +
                       "hello";
            await s.WriteAsync(Encoding.ASCII.GetBytes(resp));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/conflict-cl");
            Assert.AreEqual(HttpStatusCode.BadGateway, r.StatusCode,
                "Conflicting Content-Length values must be rejected with 502.");
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task BothTransferEncodingAndContentLength_ContentLengthStripped_ResponseDelivered()
    {
        // Bug class: a response with both Transfer-Encoding and Content-Length is incorrectly rejected
        // instead of being normalized (CL removed, TE takes precedence per RFC 9112 §6.3).
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            var resp = "HTTP/1.1 200 OK\r\n" +
                       "Content-Length: 5\r\n" +
                       "Transfer-Encoding: chunked\r\n" +
                       "Connection: close\r\n\r\n" +
                       "5\r\nhello\r\n0\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(resp));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/both-te-cl");
            // RFC 9112: CL is removed, TE (chunked) drives framing — response is valid.
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode,
                "A response with TE+CL must be normalized (not rejected); CL is stripped.");
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task EmptyBody_204_ForwardedWithoutHanging()
    {
        // Bug class: empty 204 No Content causes the lite path to wait for body bytes that never arrive.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/empty");
            Assert.AreEqual(HttpStatusCode.NoContent, r.StatusCode);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task NotFound_404_ForwardedCorrectly()
    {
        // Bug class: 4xx responses on the lite path are swallowed or replaced with a 502.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 404 Not Found\r\nContent-Length: 9\r\nConnection: close\r\n\r\nnot found"));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/missing");
            Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task BeforeRequest_NoopSubscriber_SessionLitePathUsed_BodyReturned()
    {
        // Bug class: ForwardH1TerminateSessionLiteAsync is never entered when a noop BeforeRequest
        // is present; the proxy skips it and goes to the full-session path needlessly.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("session-lite-body"));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        var beforeCalled = 0;
        proxy.BeforeRequest += (_, _) => { Interlocked.Increment(ref beforeCalled); return Task.CompletedTask; };
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/sessionlite");
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("session-lite-body", await r.Content.ReadAsStringAsync());
            Assert.AreEqual(1, beforeCalled, "BeforeRequest must fire on the session-lite path.");
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task BeforeResponse_Subscriber_BodyAccessibleThroughEventArgs()
    {
        // Bug class: ForwardH1TerminateSessionLiteAsync coalesces the body but does not assign
        // response.Body before the BeforeResponse hook fires, so GetResponseBodyAsString returns null.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("hook-accessible", keepAlive: false));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        string? seenBody = null;
        proxy.BeforeResponse += async (_, e) =>
        {
            seenBody = await e.GetResponseBodyAsString();
        };
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/hook");
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("hook-accessible", seenBody,
                "BeforeResponse must be able to read the response body on the session-lite path.");
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task InterimResponse_FallsBackToFullSessionPath_FinalResponseDelivered()
    {
        // Bug class: a 103 Early Hints from the origin raises H1TerminateLiteFallbackException;
        // the proxy must catch it and re-process via the full session path, not return an error.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            // RFC 8297 103 Early Hints then a normal 200
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 103 Early Hints\r\n" +
                "Link: </style.css>; rel=preload\r\n\r\n"));
            await s.WriteAsync(OkWithBody("after-103", keepAlive: false));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/interim");
            // The final 200 with body must arrive; the 103 is informational and not the final response.
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("after-103", await r.Content.ReadAsStringAsync());
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ForwardCleartext_False_ProxyUsesHttpsToTlsOrigin()
    {
        // Bug class: ForwardCleartext=false is the default; the proxy must open a TLS connection
        // to the origin when the client request arrives over HTTPS, not plain HTTP.
        // Uses a raw TLS origin (no Kestrel ALPN negotiation complexity).
        using var server = new Helpers.Http11OnlyOriginServer(TestCertificateAuthority.ServerCertificate);

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };

        // ForwardCleartext=false (default): proxy opens TLS to the origin.
        // Use "localhost" so the SNI matches the server certificate's CN=localhost.
        var ep2 = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
            ForwardHost = "localhost",
            ForwardPort = server.Port,
            ForwardCleartext = false,
        };
        proxy.AddEndPoint(ep2);
        proxy.Start();
        try
        {
            using var client = MakeClient();
            var r = await client.GetAsync($"https://127.0.0.1:{ep2.Port}/tlscheck");
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("h1-only-origin-ok", await r.Content.ReadAsStringAsync());
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task MultipleKeepAliveRequests_AllSucceed()
    {
        // Bug class: keep-alive request loop on the lite path exits after the first response.
        var shared = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        try
        {
            var requestCount = 0;
            shared.HandleRequest(context =>
            {
                Interlocked.Increment(ref requestCount);
                return context.Response.WriteAsync($"req-{requestCount}");
            });

            var (proxy, ep) = StartProxy(shared.HttpListeningPort);
            try
            {
                // Use a single HttpClient (which reuses the connection) for all 3 GET requests.
                using var client = MakeClient();
                for (var i = 1; i <= 3; i++)
                {
                    var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/item{i}");
                    Assert.AreEqual(HttpStatusCode.OK, r.StatusCode,
                        $"Request {i} must succeed on the keep-alive lite path.");
                }
            }
            finally { proxy.Stop(); proxy.Dispose(); }
        }
        finally { shared.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectionClose_RequestHeader_LitePathHonorsIt()
    {
        // Bug class: lite path ignores Connection: close from the client, so the proxy keeps the
        // TLS connection open after the response; the client expects it closed.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("bye", keepAlive: false));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null,
            };
            using var client = new HttpClient(handler) { Timeout = Step };
            var req = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{ep.Port}/close");
            req.Headers.ConnectionClose = true;
            var r = await client.SendAsync(req);
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("bye", await r.Content.ReadAsStringAsync());
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginRedirect_302_ForwardedToClient()
    {
        // Bug class: 3xx on the lite path is not forwarded; proxy returns a synthetic error instead.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 302 Found\r\nLocation: /new\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null,
            };
            using var client = new HttpClient(handler) { Timeout = Step };
            var r = await client.GetAsync($"https://127.0.0.1:{ep.Port}/old");
            Assert.AreEqual(HttpStatusCode.Redirect, r.StatusCode);
            Assert.AreEqual("/new", r.Headers.Location?.ToString());
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConstrainedSingleRoute_GetAgreesWithPost_AndAMatchingGetReachesTheOrigin()
    {
        // A path constraint leaves terminate-lite. An unmatched request is still forwarded to ForwardHost
        // on the session path, so GET /other and POST /other agree, and GET /api/x still reaches the origin.
        // A prefix / route stays on terminate-lite and forwards too.
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAndBodyAsync(s);
            await s.WriteAsync(OkWithBody("origin", keepAlive: false));
        });

        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            await AttachRouteAsync(proxy, origin.Port, new RouteMatch { Path = "/api", PathKind = PathMatchKind.Prefix });
            using var client = MakeClient();
            var getOther = await client.GetAsync($"https://127.0.0.1:{ep.Port}/other");
            var postOther = await client.PostAsync($"https://127.0.0.1:{ep.Port}/other", new StringContent("x"));
            Assert.AreEqual((int)postOther.StatusCode, (int)getOther.StatusCode);
            var matched = await client.GetAsync($"https://127.0.0.1:{ep.Port}/api/x");
            Assert.AreEqual("origin", await matched.Content.ReadAsStringAsync());
        }
        finally { proxy.Stop(); proxy.Dispose(); }

        var (control, controlEp) = StartProxy(origin.Port);
        try
        {
            await AttachRouteAsync(control, origin.Port, new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix });
            using var client = MakeClient();
            var forwarded = await client.GetAsync($"https://127.0.0.1:{controlEp.Port}/other");
            Assert.AreEqual(HttpStatusCode.OK, forwarded.StatusCode);
            Assert.AreEqual("origin", await forwarded.Content.ReadAsStringAsync());
        }
        finally { control.Stop(); control.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LiteRequest_IsCountedOnce_AndTheActiveGaugeReturns()
    {
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("ok", keepAlive: false));
        });
        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            await AttachRouteAsync(proxy, origin.Port, new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix });
            using var listener = new MeterListener();
            long requests = 0;
            long duration = 0;
            long active = 0;
            string? protocol = null;
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == ProxyMetrics.MeterName &&
                    instrument.Name is "twp.proxy.requests" or "twp.proxy.request.duration" or "twp.proxy.requests.active")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            {
                if (instrument.Name == "twp.proxy.requests")
                {
                    requests += measurement;
                    foreach (var tag in tags)
                    {
                        if (tag.Key == "protocol")
                            protocol = tag.Value?.ToString();
                    }
                }
                else if (instrument.Name == "twp.proxy.requests.active")
                {
                    active += measurement;
                }
            });
            listener.SetMeasurementEventCallback<double>((_, measurement, _, _) =>
            {
                if (measurement > 0)
                    duration++;
            });
            listener.Start();
            var enabledBy = Environment.TickCount64 + 1_000;
            while (!ProxyMetrics.RequestMetricsEnabled && Environment.TickCount64 < enabledBy)
                await Task.Delay(1);
            Assert.IsTrue(ProxyMetrics.RequestMetricsEnabled, "the listener did not attach before the request");
            using var client = MakeClient();
            var response = await client.GetAsync($"https://127.0.0.1:{ep.Port}/");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            // The response bytes are on the wire before the counter is updated, so wait for that update.
            var countedBy = Environment.TickCount64 + 2_000;
            while (requests == 0 && Environment.TickCount64 < countedBy)
                await Task.Delay(1);
            // NoteLiteReply runs after the response is flushed, so the client can
            // observe the status before the counter callback.
            // ProxyMetrics.RecordRequest adds the request counter before it records the duration
            // histogram, so waiting only on `requests` can reach Assert.AreEqual(1, duration) while
            // the duration callback is still pending. Wait on the duration sample too: it is the
            // later of the two and therefore the honest readiness signal for both assertions.
            var metricDeadline = DateTime.UtcNow.AddSeconds(2);
            while ((requests < 1 || duration < 1) && DateTime.UtcNow < metricDeadline)
                await Task.Delay(15);
            Assert.AreEqual(1, requests);
            Assert.AreEqual("h1", protocol);
            Assert.AreEqual(1, duration);
            Assert.AreEqual(0, active);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LiteRequest_WithoutAListener_StillReturns200()
    {
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("ok", keepAlive: false));
        });
        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            await AttachRouteAsync(proxy, origin.Port, new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix });
            using var client = MakeClient();
            var response = await client.GetAsync($"https://127.0.0.1:{ep.Port}/");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Interim100_IsCountedOnceAfterFallback()
    {
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
        });
        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            await AttachRouteAsync(proxy, origin.Port, new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix });
            using var listener = new MeterListener();
            long requests = 0;
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == ProxyMetrics.MeterName && instrument.Name == "twp.proxy.requests")
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => requests += measurement);
            listener.Start();
            using var client = MakeClient();
            var response = await client.GetAsync($"https://127.0.0.1:{ep.Port}/");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            // Lite must not record the fallback. The session path records after the body is written.
            var countedBy = Environment.TickCount64 + 2_000;
            while (requests == 0 && Environment.TickCount64 < countedBy)
                await Task.Delay(1);
            // NoteLiteReply runs after the response is flushed, so the client can
            // observe the status before the counter callback.
            var metricDeadline = DateTime.UtcNow.AddSeconds(2);
            while (requests < 1 && DateTime.UtcNow < metricDeadline)
                await Task.Delay(15);
            Assert.AreEqual(1, requests);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task CancelledLiteRequest_IsNotRecordedAs502()
    {
        var originReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var originHold = new CancellationTokenSource();
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            originReady.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, originHold.Token);
            }
            catch (OperationCanceledException)
            {
                // The test releases the hold after the proxy has been stopped.
            }
        });
        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            await AttachRouteAsync(proxy, origin.Port, new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix });
            using var listener = new MeterListener();
            long requests = 0;
            string? statusClass = null;
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == ProxyMetrics.MeterName && instrument.Name == "twp.proxy.requests")
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            {
                if (instrument.Name != "twp.proxy.requests")
                    return;

                requests += measurement;
                foreach (var tag in tags)
                {
                    if (tag.Key == "status_class")
                        statusClass = tag.Value?.ToString();
                }
            });
            listener.Start();

            using var client = MakeClient();
            var send = client.GetAsync($"https://127.0.0.1:{ep.Port}/");
            await originReady.Task.WaitAsync(Step);
            // Stopping cancels the accept-loop token that lite observes as OperationCanceledException.
            proxy.Stop();
            try
            {
                await send;
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }

            var countedBy = Environment.TickCount64 + 2_000;
            while (requests == 0 && Environment.TickCount64 < countedBy)
                await Task.Delay(1);

            // NoteLiteReply runs after the response is flushed, so the client can
            // observe the status before the counter callback.
            var metricDeadline = DateTime.UtcNow.AddSeconds(2);
            while (requests < 1 && DateTime.UtcNow < metricDeadline)
                await Task.Delay(15);
            Assert.AreEqual(1, requests);
            Assert.AreEqual("none", statusClass);
        }
        finally
        {
            await originHold.CancelAsync();
            if (proxy.ProxyRunning)
                proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginCloses_CountsOneFailedLiteRequest()
    {
        await using var origin = Http11Origin.Start(s =>
        {
            s.Close();
            return Task.CompletedTask;
        });
        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            await AttachRouteAsync(proxy, origin.Port, new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix });
            using var listener = new MeterListener();
            long requests = 0;
            string? error = null;
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == ProxyMetrics.MeterName && instrument.Name == "twp.proxy.requests.failed")
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            {
                if (instrument.Name != "twp.proxy.requests.failed")
                    return;

                requests += measurement;
                foreach (var tag in tags)
                {
                    if (tag.Key == "error")
                        error = tag.Value?.ToString();
                }
            });
            listener.Start();
            // One raw request. HttpClient retries a reset and would count each attempt.
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, ep.Port);
            await using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("127.0.0.1");
            var payload = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            await ssl.WriteAsync(payload);
            var sink = new byte[64];
            try
            {
                while (await ssl.ReadAsync(sink) > 0)
                {
                }
            }
            catch (IOException)
            {
                // The origin closed before a status line, so the client connection ends with the failure.
            }

            // A replayable GET whose origin closes before a status line is RetryableServerConnectionException
            // with no inner exception. The existing classifier labels that Other, not a socket error.
            // NoteLiteReply runs after the response is flushed, so the client can
            // observe the status before the counter callback.
            var metricDeadline = DateTime.UtcNow.AddSeconds(2);
            while (requests < 1 && DateTime.UtcNow < metricDeadline)
                await Task.Delay(15);
            Assert.AreEqual(1, requests);
            Assert.AreEqual(ForwarderError.Other.ToString(), error);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ApiKeyDenial_OnLite_CountsPolicyDenied()
    {
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("no", keepAlive: false));
        });
        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            var manager = new ClusterManager();
            await manager.ApplyAsync(
            [
                new ClusterConfig
                {
                    Id = "c",
                    Destinations = [new DestinationConfig { Id = "d", Address = "127.0.0.1", Port = origin.Port }],
                },
            ]);
            proxy.ReverseProxy = new ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "r",
                        ClusterId = "c",
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                        Policies = ["key"],
                    },
                ],
                Policies =
                [
                    new RoutePolicyConfig
                    {
                        Name = "key",
                        Kind = "apiKey",
                        HeaderName = "X-Api-Key",
                        HeaderValue = "secret",
                    },
                ],
                ClusterManager = manager,
                RouteMatcher = new RouteMatcher(),
                LoadBalancer = new LoadBalancer(),
            };
            using var listener = new MeterListener();
            long requests = 0;
            string? error = null;
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == ProxyMetrics.MeterName && instrument.Name == "twp.proxy.requests.failed")
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
            {
                requests += measurement;
                foreach (var tag in tags)
                {
                    if (tag.Key == "error")
                        error = tag.Value?.ToString();
                }
            });
            listener.Start();
            using var client = MakeClient();
            var response = await client.GetAsync($"https://127.0.0.1:{ep.Port}/");
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            // NoteLiteReply runs after the response is flushed, so the client can
            // observe the status before the counter callback.
            var metricDeadline = DateTime.UtcNow.AddSeconds(2);
            while (requests < 1 && DateTime.UtcNow < metricDeadline)
                await Task.Delay(15);
            Assert.AreEqual(1, requests);
            Assert.AreEqual(ForwarderError.PolicyDenied.ToString(), error);
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    /// <summary>Reads the header block and a Content-Length body so a POST is not cut off mid-request.</summary>
    private static async Task DrainRequestAndBodyAsync(Stream stream)
    {
        var header = new List<byte>(128);
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return;
            }

            header.Add(one[0]);
            if (header.Count >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n')
            {
                break;
            }
        }

        var text = Encoding.ASCII.GetString(header.ToArray());
        var length = 0;
        foreach (var line in text.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line.AsSpan(line.IndexOf(':') + 1).Trim(), out var parsed))
            {
                length = parsed;
            }
        }

        while (length > 0)
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return;
            }

            length--;
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ApiKeyDenial_OnLite_EchoesTheCorsOrigin()
    {
        await using var origin = Http11Origin.Start(async s =>
        {
            await DrainRequestAsync(s);
            await s.WriteAsync(OkWithBody("no", keepAlive: false));
        });
        var (proxy, ep) = StartProxy(origin.Port);
        try
        {
            var cors = new RoutePolicyConfig { Name = "cors", Kind = "cors", Origins = "https://app.example.com" };
            var key = new RoutePolicyConfig { Name = "key", Kind = "apiKey", HeaderName = "X-Api-Key", HeaderValue = "secret" };
            await AttachRouteAsync(proxy, origin.Port, new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix }, [key, cors]);
            using var client = MakeClient();
            var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{ep.Port}/");
            request.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
            var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.IsTrue(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allow));
            Assert.AreEqual("https://app.example.com", string.Join(",", allow!));
            Assert.IsTrue(response.Headers.TryGetValues("Vary", out var vary));
            StringAssert.Contains(string.Join(",", vary!), "Origin");
        }
        finally { proxy.Stop(); proxy.Dispose(); }
    }

    private static async Task AttachRouteAsync(
        ProxyServer proxy, int originPort, RouteMatch match, RoutePolicyConfig[]? policies = null)
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Destinations = [new DestinationConfig { Id = "d", Address = "127.0.0.1", Port = originPort }],
            },
        ]);
        var names = policies is null ? null : new string[policies.Length];
        if (policies is not null)
        {
            for (var i = 0; i < policies.Length; i++)
            {
                names![i] = policies[i].Name;
            }
        }

        proxy.ReverseProxy = new ReverseProxyOptions
        {
            Routes = [new RouteConfig { Id = "r", ClusterId = "c", Match = match, Policies = names }],
            Policies = policies,
            ClusterManager = manager,
            RouteMatcher = new RouteMatcher(),
            LoadBalancer = new LoadBalancer(),
        };
    }
}
