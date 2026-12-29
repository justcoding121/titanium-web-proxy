#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Transforms;
using Http3Frame = Titanium.Web.Proxy.Http3.Http3Frame;
using Http3VarInt = Titanium.Http3.Http3VarInt;

namespace Titanium.Web.Proxy.IntegrationTests;

[DoNotParallelize]
[TestClass]
[TestCategory("Regression-2026-10-07")]
public partial class Http3ManagedOriginFailureStatusTests
{
    [GeneratedRegex("at Titanium|SocketException|Stack")]
    private static partial Regex FailureDetailRegex();

    private static int RefusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<Started> StartManagedReverseProxyAsync(
        int originPort, int destinationPort, Action<ProxyServer>? configure = null,
        PassiveHealthConfig? passive = null, RetryConfig? retry = null,
        IReadOnlyList<DestinationConfig>? destinations = null,
        UpstreamHttpProtocol upstreamProtocol = UpstreamHttpProtocol.Http11,
        bool originUseHttps = false)
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c1",
                Destinations = destinations ??
                [
                    new DestinationConfig
                    {
                        Id = "c1-d0",
                        Address = "127.0.0.1",
                        Port = destinationPort,
                        UseHttps = originUseHttps,
                    },
                ],
                HealthCheck = passive is null ? null : new HealthCheckConfig { Passive = passive },
            },
        ]);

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
        proxy.ReverseProxy = new ReverseProxyOptions
        {
            Routes =
            [
                new RouteConfig
                {
                    Id = "r",
                    ClusterId = "c1",
                    Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                    Retry = retry,
                },
            ],
            ClusterManager = manager,
            RouteMatcher = new RouteMatcher(),
            LoadBalancer = new LoadBalancer(),
            TransformEngine = new TransformEngine(),
        };
        configure?.Invoke(proxy);

        var quic = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = !originUseHttps,
        };
        quic.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = upstreamProtocol;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(quic);
        proxy.Start();

        return new Started(proxy, quic, manager);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginRefused_Returns502_AndConnectionStaysUsable()
    {
        var dead = RefusedPort();
        await using var origin = new ProtocolMatrixTests.RecordingOrigin((_, _) => (200, "live-ok"));
        await using var started = await StartManagedReverseProxyAsync(dead, dead);

        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);
        var response = await client.SendAsync($"127.0.0.1:{dead}", "/dead");

        Assert.AreEqual(502, response.StatusCode, response.TextBody);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.TextBody));
        StringAssert.Contains(response.TextBody, "Bad Gateway");
        StringAssert.DoesNotMatch(response.TextBody, FailureDetailRegex());

        await started.Manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c1",
                Destinations =
                [
                    new DestinationConfig
                    {
                        Id = "c1-d0",
                        Address = "127.0.0.1",
                        Port = origin.Port,
                        UseHttps = false,
                    },
                ],
            },
        ]);

        var second = await client.SendAsync($"127.0.0.1:{origin.Port}", "/live");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("live-ok", second.TextBody);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginConnectTimeout_Returns504()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var fillers = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var filler = new TcpClient();
                fillers.Add(filler);
                var connect = filler.ConnectAsync(IPAddress.Loopback, port);
                if (await Task.WhenAny(connect, Task.Delay(300)) != connect)
                    break;
            }

            await using var started = await StartManagedReverseProxyAsync(
                port, port, proxy => proxy.ConnectTimeOutSeconds = 1);
            await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);
            var response = await client.SendAsync($"127.0.0.1:{port}", "/timeout");

            Assert.AreEqual(504, response.StatusCode, response.TextBody);
            StringAssert.Contains(response.TextBody, "Gateway Timeout");
        }
        finally
        {
            foreach (var filler in fillers)
                filler.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginClosesWithoutAnswer_Returns502()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var accept = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                using var accepted = await listener.AcceptTcpClientAsync(cts.Token);
                await Task.Yield();
            }
        });

        try
        {
            await using var started = await StartManagedReverseProxyAsync(port, port);
            await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);
            var response = await client.SendAsync($"127.0.0.1:{port}", "/eof");

            Assert.AreEqual(502, response.StatusCode, response.TextBody);
            StringAssert.Contains(response.TextBody, "Bad Gateway");
        }
        finally
        {
            await cts.CancelAsync();
            listener.Stop();
            try { await accept; } catch { }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task H3Client_OriginConnectionClosesWithoutFin_AbortsResponse()
    {
        await using var origin = await ManagedH3Origin.StartAsync();
        origin.DropConnectionWithoutFin = true;
        var logs = new LevelCapturingLoggerFactory();
        await using var started = await StartManagedReverseProxyAsync(
            origin.Port, origin.Port,
            configure: proxy =>
            {
                proxy.Logging.LoggerFactory = logs;
                proxy.ApplyLoggingConfiguration();
            },
            upstreamProtocol: UpstreamHttpProtocol.Http3,
            originUseHttps: true);
        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);

        var response = await client.SendAsync(
            $"localhost:{origin.Port}", "/partial", onResponseHeaders: origin.SignalDrop);

        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.IsTrue(response.Aborted, "a connection closed without a FIN must abort the H3 response");
        Assert.IsFalse(response.EndedCleanly);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Http11Client_OriginConnectionClosesWithoutFin_AbortsResponse()
    {
        await using var origin = await ManagedH3Origin.StartAsync();
        origin.DropConnectionWithoutFin = true;
        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttp2 = false,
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
        proxy.BeforeRequest += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };
        var tcp = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
            GenericCertificateName = "localhost",
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
        };
        proxy.AddEndPoint(tcp);
        proxy.Start();
        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            using var response = await client.GetAsync(
                $"https://localhost:{tcp.Port}/partial", HttpCompletionOption.ResponseHeadersRead);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            origin.SignalDrop();

            string body = string.Empty;
            try
            {
                body = await response.Content.ReadAsStringAsync();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                return;
            }

            Assert.Fail("the HTTP/1.1 client saw a complete response: " + body);
        }
        finally
        {
            await proxy.StopAsync();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginDropsAfterResponseHeaders_StillAbortsStream()
    {
        var headersRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var accept = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var accepted = await listener.AcceptTcpClientAsync(cts.Token);
                _ = Task.Run(async () =>
                {
                    using var client = accepted;
                    await using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var read = 0;
                    while (read < buffer.Length)
                    {
                        var n = await stream.ReadAsync(buffer.AsMemory(read), CancellationToken.None);
                        if (n == 0)
                            return;
                        read += n;
                        if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                            break;
                    }

                    var partial = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n");
                    await stream.WriteAsync(partial);
                    await stream.FlushAsync();
                    await headersRead.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
                    var invalidChunk = Encoding.ASCII.GetBytes("zz\r\n");
                    await stream.WriteAsync(invalidChunk);
                    await stream.FlushAsync();
                });
            }
        });

        try
        {
            await using var started = await StartManagedReverseProxyAsync(port, port);
            await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);
            var response = await client.SendAsync(
                $"127.0.0.1:{port}", "/partial", onResponseHeaders: () => headersRead.TrySetResult());

            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.IsTrue(response.Aborted, "a failed origin body must abort the H3 stream");
            Assert.IsFalse(response.EndedCleanly);
            Assert.AreEqual(1, response.HeaderBlockCount,
                $"a failure after response headers must not send a second header block: [{string.Join(",", response.HeaderStatuses)}]");
        }
        finally
        {
            await cts.CancelAsync();
            listener.Stop();
            try { await accept; } catch { }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginDropsAfterResponseHeaders_H3Origin_StillAbortsStreamWithSingleHeaderBlock()
    {
        var logs = new LevelCapturingLoggerFactory();
        await using var origin = await ManagedH3Origin.StartAsync();
        await using var started = await StartManagedReverseProxyAsync(
            origin.Port, origin.Port,
            configure: proxy =>
            {
                proxy.Logging.LoggerFactory = logs;
                proxy.ApplyLoggingConfiguration();
            },
            upstreamProtocol: UpstreamHttpProtocol.Http3,
            originUseHttps: true);
        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);
        ManagedH3Response response;
        try
        {
            response = await client.SendAsync($"localhost:{origin.Port}", "/partial");
        }
        catch (Exception ex)
        {
            Assert.Fail(ex + Environment.NewLine + logs.Describe(LogLevel.Trace));
            throw;
        }

        if (response.StatusCode != 200)
            Assert.Fail($"status={response.StatusCode} body={response.TextBody}\n{logs.Describe(LogLevel.Trace)}");

        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.IsTrue(response.Aborted, "a failed HTTP/3 origin body must abort the H3 client stream");
        Assert.IsFalse(response.EndedCleanly);
        Assert.AreEqual(1, response.HeaderBlockCount,
            $"a failure after response headers must not send a second header block: [{string.Join(",", response.HeaderStatuses)}]");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task InterimAnswerThenFailure_Returns502()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var accept = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var accepted = await listener.AcceptTcpClientAsync(cts.Token);
                _ = Task.Run(async () =>
                {
                    using var client = accepted;
                    await using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var read = 0;
                    while (read < buffer.Length)
                    {
                        var n = await stream.ReadAsync(buffer.AsMemory(read), CancellationToken.None);
                        if (n == 0)
                            return;
                        read += n;
                        if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                            break;
                    }

                    var interim = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 103 Early Hints\r\nLink: </a.css>; rel=preload\r\n\r\n");
                    await stream.WriteAsync(interim);
                    await stream.FlushAsync();
                    await Task.Delay(200);
                });
            }
        });

        var logs = new LevelCapturingLoggerFactory();
        try
        {
            await using var started = await StartManagedReverseProxyAsync(
                port, port, proxy =>
                {
                    proxy.EnableHttpInterception = true;
                    proxy.OnResponseBodyWrite += (_, _) => Task.CompletedTask;
                    proxy.Logging.LoggerFactory = logs;
                    proxy.ApplyLoggingConfiguration();
                });
            await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);
            ManagedH3Response response;
            try
            {
                response = await client.SendAsync($"127.0.0.1:{port}", "/interim");
            }
            catch (Exception ex)
            {
                Assert.Fail(ex + Environment.NewLine + logs.Describe(LogLevel.Trace));
                throw;
            }

            Assert.AreEqual(502, response.StatusCode, response.TextBody + Environment.NewLine + logs.Describe(LogLevel.Trace));
            StringAssert.Contains(response.TextBody, "Bad Gateway");
            Assert.AreEqual(2, response.HeaderBlockCount);
            Assert.AreEqual(2, response.HeaderStatuses.Count);
            Assert.AreEqual(103, response.HeaderStatuses[0]);
            Assert.AreEqual(502, response.HeaderStatuses[1]);
        }
        finally
        {
            await cts.CancelAsync();
            listener.Stop();
            try { await accept; } catch { }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SessionPath_OriginRefused_Returns502_AndEjectsPassiveDestination()
    {
        var dead = RefusedPort();
        await using var started = await StartManagedReverseProxyAsync(
            dead, dead,
            configure: proxy => proxy.EnableHttpInterception = true,
            passive: new PassiveHealthConfig { Enabled = true, ConsecutiveFailures = 1 });
        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);

        var response = await client.SendAsync($"127.0.0.1:{dead}", "/dead");
        Assert.AreEqual(502, response.StatusCode, response.TextBody);
        StringAssert.Contains(response.TextBody, "Bad Gateway");
        var deadline = Environment.TickCount64 + 5_000;
        while (started.Manager.GetDestinationState("c1-d0") != DestinationState.Unhealthy
               && Environment.TickCount64 < deadline)
        {
            await Task.Delay(25);
        }

        Assert.AreEqual(DestinationState.Unhealthy, started.Manager.GetDestinationState("c1-d0"));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SessionPath_RetrySecondDestination_ReachesSuccessBody()
    {
        var hits = 0;
        await using var origin = new ProtocolMatrixTests.RecordingOrigin((_, _) =>
            Interlocked.Increment(ref hits) == 1 ? (503, "busy") : (200, "recovered"));
        await using var started = await StartManagedReverseProxyAsync(
            origin.Port, origin.Port,
            retry: new RetryConfig { Attempts = 1 },
            destinations:
            [
                new DestinationConfig { Id = "c1-d0", Address = "127.0.0.1", Port = origin.Port, UseHttps = false },
                new DestinationConfig { Id = "c1-d1", Address = "127.0.0.1", Port = origin.Port, UseHttps = false },
            ]);
        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);

        var response = await client.SendAsync($"127.0.0.1:{origin.Port}", "/retry");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("recovered", response.TextBody);
        Assert.AreEqual(2, hits);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60_000)]
    public async Task HeadRequest_OriginRefused_Returns502WithoutBody(bool interception)
    {
        var dead = RefusedPort();
        Action<ProxyServer>? configure = interception ? proxy => proxy.EnableHttpInterception = true : null;
        await using var started = await StartManagedReverseProxyAsync(dead, dead, configure: configure);
        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);

        var response = await client.SendHeadAsync($"127.0.0.1:{dead}", "/dead");

        Assert.AreEqual(502, response.StatusCode, $"status={response.StatusCode}");
        Assert.AreEqual(string.Empty, response.TextBody);
        Assert.AreEqual(0, response.DataFrameCount, "a HEAD response must not carry a DATA frame");
        Assert.IsTrue(response.EndedCleanly);
        Assert.IsFalse(response.Aborted);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task UploadStillRunning_OriginRefused_Returns502AndStopsTheUpload()
    {
        var dead = RefusedPort();
        using var origin = Http2RawOriginServer.CreateCleartext();
        origin.HandleConnection(async connection =>
        {
            await connection.SendInitialSettingsAsync();
            var (streamId, _, _) = await connection.ReadRequestAsync();
            var headers = connection.EncodeHeaders(
                new[] { (":status", "200") }, Array.Empty<(string, string)>());
            await connection.WriteHeaderBlockAsync(streamId, headers, endStream: false);
            await connection.WriteFrameAsync(
                Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "live-ok"u8.ToArray());
        });
        await using var started = await StartManagedReverseProxyAsync(
            dead, dead, upstreamProtocol: UpstreamHttpProtocol.Http2);
        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);

        var upload = await client.SendUnfinishedUploadAsync($"127.0.0.1:{dead}", "/upload", 1048576, 1000);

        Assert.AreEqual(502, upload.Response.StatusCode, upload.Response.TextBody);
        StringAssert.Contains(upload.Response.TextBody, "Bad Gateway");
        Assert.IsTrue(upload.Response.EndedCleanly, "the 502 response must end cleanly");
        Assert.IsFalse(upload.Response.Aborted);

        Assert.IsInstanceOfType<QuicException>(
            upload.NextWriteError,
            $"write failure type={upload.NextWriteError?.GetType().FullName ?? "null"}");
        var writeFailure = (QuicException)upload.NextWriteError!;
        Assert.AreEqual(QuicError.OperationAborted, writeFailure.QuicError,
            $"app={writeFailure.ApplicationErrorCode} msg={writeFailure.Message}");
        Assert.AreEqual((long)Http3ErrorCode.NoError, writeFailure.ApplicationErrorCode,
            "the proxy must stop the upload with H3_NO_ERROR");

        await started.Manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c1",
                Destinations =
                [
                    new DestinationConfig
                    {
                        Id = "c1-d0",
                        Address = "127.0.0.1",
                        Port = origin.Port,
                        UseHttps = false,
                    },
                ],
            },
        ]);

        var second = await client.SendAsync($"127.0.0.1:{origin.Port}", "/live");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("live-ok", second.TextBody);
    }

    [TestMethod]
    public void OriginFailureResponses_Capacity_MapsTo503WithRetryAfter()
    {
        var response = OriginFailureResponses.CreateResponse(
            new UpstreamCapacityException("k", 1), new Version(3, 0));

        Assert.AreEqual(503, response.StatusCode);
        Assert.AreEqual("Service Unavailable. The upstream connection limit was reached.", response.BodyString);
        Assert.AreEqual("1", response.Headers.GetHeaderValueOrNull("Retry-After"));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ClientAbort_ReceivesNoResponse_AndConnectionStaysUsable()
    {
        var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var accept = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var accepted = await listener.AcceptTcpClientAsync(cts.Token);
                _ = Task.Run(async () =>
                {
                    using var client = accepted;
                    await using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var read = 0;
                    while (read < buffer.Length)
                    {
                        var n = await stream.ReadAsync(buffer.AsMemory(read), cts.Token);
                        if (n == 0)
                            return;
                        read += n;
                        if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                            break;
                    }

                    requestSeen.TrySetResult();
                    await release.Task.WaitAsync(cts.Token);
                });
            }
        });

        try
        {
            await using var started = await StartManagedReverseProxyAsync(port, port);
            await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);
            using var cancel = new CancellationTokenSource();
            var send = client.SendAsync($"127.0.0.1:{port}", "/cancel", cancellationToken: cancel.Token);
            await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancel.CancelAsync();

            await Assert.ThrowsAsync<OperationCanceledException>(async () => await send);
            release.TrySetResult();

            var refused = RefusedPort();
            var second = await client.SendAsync($"127.0.0.1:{refused}", "/after");
            Assert.AreEqual(502, second.StatusCode, second.TextBody);
        }
        finally
        {
            release.TrySetResult();
            await cts.CancelAsync();
            listener.Stop();
            try { await accept; } catch { }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Early413WithStopSending_Returns413_Not502_AndReusesOriginConnection()
    {
        await using var origin = await ManagedH3Origin.StartAsync();
        origin.Handler = async (_, stream, token) =>
        {
            var headers = await Http3Frame.ReadAsync(stream, 64 * 1024, token);
            if (headers is null)
                return;
            var path = string.Empty;
            try
            {
                foreach (var (name, value) in QpackDecoder.Decode(headers.Payload.Span))
                {
                    if (name == ":path")
                        path = value;
                }
            }
            finally
            {
                headers.ReturnPayload();
            }

            if (path == "/upload")
            {
                var responseHeaders = QpackEncoder.Encode([(":status", "413")]);
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, responseHeaders, token,
                    completeWrites: true);
                stream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.RequestCancelled);
                await Task.Delay(Timeout.Infinite, token);
                return;
            }

            await Http3Frame.WriteHeadersAndDataAsync(stream, QpackEncoder.Encode([(":status", "200")]),
                Encoding.UTF8.GetBytes("ok"), token, completeWrites: true);
        };

        await using var started = await StartManagedReverseProxyAsync(
            origin.Port, origin.Port,
            configure: proxy => proxy.EnableHttpInterception = true,
            upstreamProtocol: UpstreamHttpProtocol.Http3,
            originUseHttps: true);
        await using var client = await ManagedH3Client.ConnectAsync(started.Quic.Port);

        var upload = await client.SendStreamingUploadAsync(
            $"localhost:{origin.Port}", "/upload", 16 * 1024 * 1024);

        Assert.AreEqual(413, upload.StatusCode,
            $"early 413 must reach the client instead of 502; body={upload.TextBody}");

        var second = await client.SendAsync($"localhost:{origin.Port}", "/after");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok", second.TextBody);
        Assert.AreEqual(1, origin.AcceptedConnections,
            "the origin QUIC connection must stay pooled and reused after an early 413");
    }

    private sealed class Started(
        ProxyServer server, TransparentQuicProxyEndPoint quic, ClusterManager manager) : IAsyncDisposable
    {
        public TransparentQuicProxyEndPoint Quic { get; } = quic;

        public ClusterManager Manager { get; } = manager;

        public async ValueTask DisposeAsync()
        {
            if (server.ProxyRunning)
                await server.StopAsync();
            server.Dispose();
        }
    }

    private sealed class ManagedH3Origin : IAsyncDisposable
    {
        private readonly ManagedQuicListener listener;
        private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(30));
        private readonly Task acceptTask;
        private readonly TaskCompletionSource drop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int acceptedConnections;

        private ManagedH3Origin(ManagedQuicListener listener)
        {
            this.listener = listener;
            acceptTask = AcceptLoopAsync();
        }

        internal int Port => listener.LocalEndPoint.Port;

        internal int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        internal Func<ManagedQuicConnection, ManagedQuicStream, CancellationToken, Task>? Handler { get; set; }

        internal bool DropConnectionWithoutFin { get; set; }

        internal void SignalDrop() => drop.TrySetResult();

        internal static async Task<ManagedH3Origin> StartAsync()
        {
            var listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = TestCertificateAuthority.ServerCertificate,
                        ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
                    },
                }),
            });
            return new ManagedH3Origin(listener);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var connection = await listener.AcceptConnectionAsync(lifetime.Token);
                    Interlocked.Increment(ref acceptedConnections);
                    _ = HandleConnectionAsync(connection);
                }
            }
            catch (Exception)
            {
                // Listener closed.
            }
        }

        private async Task HandleConnectionAsync(ManagedQuicConnection connection)
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var stream = await connection.AcceptPeerInitiatedStreamAsync(lifetime.Token);
                    if (stream.Type == QuicStreamType.Unidirectional)
                        _ = DrainAsync(stream);
                    else
                        _ = HandleRequestAsync(connection, stream);
                }
            }
            catch (Exception)
            {
                // Connection closed.
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }

        private async Task DrainAsync(ManagedQuicStream stream)
        {
            var buffer = new byte[1024];
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    if (await stream.ReadAsync(buffer, lifetime.Token) == 0)
                        return;
                }
            }
            catch (Exception)
            {
                // Stream or connection ended.
            }
        }

        private async Task HandleRequestAsync(ManagedQuicConnection connection, ManagedQuicStream stream)
        {
            try
            {
                if (Handler is { } handler)
                {
                    await handler(connection, stream, lifetime.Token);
                    return;
                }

                var requestHeaders = await Http3Frame.ReadAsync(stream, 64 * 1024, lifetime.Token);
                if (requestHeaders is null)
                    return;
                requestHeaders.ReturnPayload();
                var responseHeaders = QpackEncoder.Encode(
                    [(":status", "200")]);
                await Http3Frame.WriteHeadersAndDataAsync(
                    stream, responseHeaders, Encoding.UTF8.GetBytes("part"), lifetime.Token);
                await connection.PingAsync(lifetime.Token);
                if (DropConnectionWithoutFin)
                {
                    await drop.Task.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token);
                    await connection.CloseAsync((long)Http3ErrorCode.InternalError, lifetime.Token);
                    return;
                }

                await Task.Delay(300, lifetime.Token);
                stream.Abort(QuicAbortDirection.Write, (long)Http3ErrorCode.InternalError);
                await connection.PingAsync(lifetime.Token);
                await Task.Delay(Timeout.Infinite, lifetime.Token);
            }
            catch (Exception)
            {
                // Test ends or the client closes the connection.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await lifetime.CancelAsync();
            await listener.DisposeAsync();
            try
            {
                await acceptTask;
            }
            catch (Exception)
            {
                // Listener already closed.
            }
            lifetime.Dispose();
        }
    }

    private sealed class ManagedH3Response
    {
        internal ManagedH3Response(
            int statusCode, string body, bool aborted, bool endedCleanly,
            int headerBlockCount, IReadOnlyList<int> headerStatuses, int dataFrameCount)
        {
            StatusCode = statusCode;
            TextBody = body;
            Aborted = aborted;
            EndedCleanly = endedCleanly;
            HeaderBlockCount = headerBlockCount;
            HeaderStatuses = headerStatuses;
            DataFrameCount = dataFrameCount;
        }

        internal int StatusCode { get; }
        internal string TextBody { get; }
        internal bool Aborted { get; }
        internal bool EndedCleanly { get; }
        internal int HeaderBlockCount { get; }
        internal IReadOnlyList<int> HeaderStatuses { get; }
        internal int DataFrameCount { get; }
    }

    private sealed class ManagedH3UploadResult(ManagedH3Response response, Exception? nextWriteError)
    {
        internal ManagedH3Response Response { get; } = response;
        internal Exception? NextWriteError { get; } = nextWriteError;
    }

    private sealed class ManagedH3Client : IAsyncDisposable
    {
        private readonly ManagedQuicConnection connection;
        private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(30));

        private ManagedH3Client(ManagedQuicConnection connection)
        {
            this.connection = connection;
            _ = DrainPeerAsync();
        }

        internal static async Task<ManagedH3Client> ConnectAsync(int port)
        {
            var connection = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
                HandshakeTimeout = TimeSpan.FromSeconds(10),
                MaxInboundBidirectionalStreams = 0,
                MaxInboundUnidirectionalStreams = 8,
                DefaultStreamErrorCode = (long)Http3ErrorCode.RequestCancelled,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                        cert != null && TestCertificateAuthority.Validate(cert, errors),
                },
            });
            var client = new ManagedH3Client(connection);
            await client.WriteControlAsync();
            return client;
        }

        internal async Task<ManagedH3Response> SendAsync(
            string authority, string path, Action? onResponseHeaders = null,
            CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            var token = linked.Token;
            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
            await WriteRequestHeadersAsync(stream, "GET", authority, path, token);
            stream.CompleteWrites();
            return await ReadResponseAsync(stream, token, onResponseHeaders);
        }

        internal async Task<ManagedH3Response> SendHeadAsync(
            string authority, string path, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            var token = linked.Token;
            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
            await WriteRequestHeadersAsync(stream, "HEAD", authority, path, token);
            stream.CompleteWrites();
            return await ReadResponseAsync(stream, token);
        }

        internal async Task<ManagedH3Response> SendStreamingUploadAsync(
            string authority, string path, int contentLength, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            var token = linked.Token;
            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
            var headers = BuildRequestHeaders("POST", authority, path);
            headers.Add(("content-length", contentLength.ToString(CultureInfo.InvariantCulture)));
            await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), token);

            var writerTask = Task.Run(async () =>
            {
                var slice = new byte[16 * 1024];
                try
                {
                    for (var sent = 0; sent < contentLength; sent += slice.Length)
                    {
                        await Http3Frame.WriteAsync(stream, Http3FrameType.Data, slice, token);
                        await Task.Delay(1, token);
                    }
                }
                catch (Exception)
                {
                    // Expected: the proxy or origin ends the request side once the early response is sent.
                }
            }, CancellationToken.None);

            try
            {
                return await ReadResponseAsync(stream, token);
            }
            finally
            {
                // The writer must stop before the stream is disposed and its pooled shell can be
                // reused by the next request on this connection.
                await linked.CancelAsync();
                await writerTask;
            }
        }

        internal async Task<ManagedH3UploadResult> SendUnfinishedUploadAsync(
            string authority, string path, int contentLength, int payloadBytes,
            CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            var token = linked.Token;
            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
            var headers = BuildRequestHeaders("POST", authority, path);
            headers.Add(("content-length", contentLength.ToString(CultureInfo.InvariantCulture)));
            await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), token);
            await Http3Frame.WriteAsync(stream, Http3FrameType.Data, new byte[payloadBytes], token);

            var writerTask = Task.Run(async () =>
            {
                var writeDeadline = Environment.TickCount64 + 5_000;
                while (Environment.TickCount64 < writeDeadline)
                {
                    await Task.Yield();
                    try
                    {
                        await stream.WriteAsync(new byte[] { 0x21 }, token);
                    }
                    catch (Exception ex)
                    {
                        return ex;
                    }
                }

                return (Exception?)null;
            }, token);

            var nextWriteError = await writerTask;
            var response = await ReadResponseAsync(stream, token);

            return new ManagedH3UploadResult(response, nextWriteError);
        }

        private static List<(string Name, string Value)> BuildRequestHeaders(
            string method, string authority, string path) =>
        [
            (":method", method),
            (":scheme", "https"),
            (":authority", authority),
            (":path", path),
        ];

        private static async Task WriteRequestHeadersAsync(
            ManagedQuicStream stream, string method, string authority, string path, CancellationToken token)
        {
            var headers = BuildRequestHeaders(method, authority, path);
            await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), token);
        }

        private static async Task<ManagedH3Response> ReadResponseAsync(
            ManagedQuicStream stream, CancellationToken token, Action? onResponseHeaders = null)
        {
            var headerStatuses = new List<int>();
            var headerBlockCount = 0;
            var status = 0;
            while (true)
            {
                var headersFrame = await Http3Frame.ReadAsync(stream, 64 * 1024, token);
                if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
                    throw new InvalidOperationException(
                        headersFrame is null
                            ? "Expected response HEADERS frame, got end of stream."
                            : $"Expected response HEADERS frame, got 0x{headersFrame.Type:X}.");

                headerBlockCount++;
                var decodedStatus = 0;
                try
                {
                    foreach (var (name, value) in QpackDecoder.Decode(headersFrame.Payload.Span))
                    {
                        if (name == ":status" && int.TryParse(value, out var code))
                            decodedStatus = code;
                    }
                }
                finally
                {
                    headersFrame.ReturnPayload();
                }

                headerStatuses.Add(decodedStatus);
                if (decodedStatus is >= 100 and < 200)
                    continue;
                status = decodedStatus;
                onResponseHeaders?.Invoke();
                break;
            }

            var body = new List<byte>();
            var aborted = false;
            var endedCleanly = false;
            var dataFrameCount = 0;
            try
            {
                while (true)
                {
                    var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, token);
                    if (frame is null)
                    {
                        endedCleanly = true;
                        break;
                    }

                    try
                    {
                        if (frame.Type == Http3FrameType.Data)
                        {
                            dataFrameCount++;
                            body.AddRange(frame.Payload.ToArray());
                        }
                        else if (frame.Type == Http3FrameType.Headers)
                        {
                            headerBlockCount++;
                            headerStatuses.Add(0);
                        }
                    }
                    finally
                    {
                        frame.ReturnPayload();
                    }
                }
            }
            catch (QuicException)
            {
                aborted = true;
            }

            return new ManagedH3Response(
                status, Encoding.UTF8.GetString(body.ToArray()), aborted, endedCleanly,
                headerBlockCount, headerStatuses, dataFrameCount);
        }

        private async Task WriteControlAsync()
        {
            ManagedQuicStream control = await connection.OpenOutboundStreamAsync(
                QuicStreamType.Unidirectional, lifetime.Token);
            var type = new byte[8];
            var count = Http3VarInt.Write(type, Http3StreamType.Control);
            await control.WriteAsync(type.AsMemory(0, count), lifetime.Token);
            var settings = new Http3Settings();
            settings.SetQpackMaxTableCapacity(0);
            settings.SetQpackBlockedStreams(0);
            await Http3Frame.WriteAsync(control, Http3FrameType.Settings, settings.Serialize(), lifetime.Token);
            await connection.PingAsync(lifetime.Token);
        }

        private async Task DrainPeerAsync()
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    ManagedQuicStream inbound = await connection.AcceptInboundUnidirectionalStreamAsync(lifetime.Token);
                    _ = DrainOneAsync(inbound);
                }
            }
            catch (Exception)
            {
                // Connection closed.
            }
        }

        private async Task DrainOneAsync(ManagedQuicStream stream)
        {
            var buffer = new byte[1024];
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    if (await stream.ReadAsync(buffer, lifetime.Token) == 0)
                        return;
                }
            }
            catch (Exception)
            {
                // Stream ended with the connection.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await lifetime.CancelAsync();
            await connection.DisposeAsync();
            lifetime.Dispose();
        }
    }
}
