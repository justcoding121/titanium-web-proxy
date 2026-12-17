using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Transforms;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
[DoNotParallelize]
public class H1H2SessionlessFastPathTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task GetHeadAndSmallPost_StayOnFastPath_AndCoalesce()
    {
        var posts = new List<int>();
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, headers, body) = await connection.ReadRequestAsync();
                var method = Header(headers, ":method");
                if (method == "POST")
                    lock (posts) posts.Add(body.Length);
                var payload = method == "HEAD" ? Array.Empty<byte>() : Encoding.ASCII.GetBytes("ok-" + method);
                var extra = new List<(string, string)> { ("content-length", payload.Length.ToString()) };
                var block = connection.EncodeHeaders([(":status", "200")], extra);
                await connection.WriteHeaderBlockAsync(streamId, block, endStream: payload.Length == 0);
                if (payload.Length > 0)
                    await connection.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, payload);
            }
        });

        await using var proxy = await StartProxyAsync(origin.Port);
        var before = H1H2SessionlessFastPath.Exchanges;
        var coalesced = Http2OriginConnection.CoalescedBodySends;
        var get = await ExchangeAsync(proxy.Port, "GET /g HTTP/1.1\r\nHost: localhost\r\n\r\n");
        var head = await ExchangeAsync(proxy.Port, "HEAD /h HTTP/1.1\r\nHost: localhost\r\n\r\n");
        var post = await ExchangeAsync(proxy.Port, "POST /p HTTP/1.1\r\nHost: localhost\r\nContent-Length: 4\r\n\r\nbody");
        var absolute = await ExchangeAsync(proxy.Port, "GET http://localhost/abs HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.AreEqual(200, absolute.Status);
        Assert.AreEqual(200, get.Status);
        Assert.AreEqual("ok-GET", Encoding.ASCII.GetString(get.Body));
        Assert.AreEqual(200, head.Status);
        Assert.AreEqual(0, head.Body.Length);
        Assert.AreEqual(200, post.Status);
        Assert.AreEqual("ok-POST", Encoding.ASCII.GetString(post.Body));
        Assert.IsTrue(H1H2SessionlessFastPath.Exchanges >= before + 3);
        Assert.IsTrue(Http2OriginConnection.CoalescedBodySends > coalesced);
        lock (posts) Assert.IsTrue(posts.Contains(4));
        Assert.AreEqual(0, proxy.BeforeHits);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KeepAlive_ReusesClientConnection()
    {
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            for (var i = 0; i < 4; i++)
            {
                var (streamId, _, _) = await connection.ReadRequestAsync();
                var block = connection.EncodeHeaders([(":status", "200")], [("content-length", "1")]);
                await connection.WriteHeaderBlockAsync(streamId, block, endStream: false);
                await connection.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "k"u8.ToArray());
            }
        });
        await using var proxy = await StartProxyAsync(origin.Port);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = tcp.GetStream();
        var first = await ExchangeOnAsync(stream, "GET /a HTTP/1.1\r\nHost: localhost\r\nConnection: keep-alive\r\n\r\n");
        var second = await ExchangeOnAsync(stream, "GET /b HTTP/1.1\r\nHost: localhost\r\nConnection: keep-alive\r\n\r\n");
        Assert.AreEqual(200, first.Status);
        Assert.AreEqual("k", Encoding.ASCII.GetString(first.Body));
        Assert.AreEqual(200, second.Status);
        Assert.AreEqual("k", Encoding.ASCII.GetString(second.Body));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LargePost_FallsBackToSessionPath_StillProxies()
    {
        var seen = 0;
        await using var origin = StartOrigin(async (connection, _) =>
        {
            var settings = new byte[6];
            settings[1] = 0x4;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(settings.AsSpan(2), 1024 * 1024);
            await connection.WriteFrameAsync(Http2FrameType.Settings, 0, 0, settings);
            var window = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(window, 1024 * 1024);
            await connection.WriteFrameAsync(Http2FrameType.WindowUpdate, 0, 0, window);
            var (streamId, _, body) = await connection.ReadRequestAsync();
            Interlocked.Exchange(ref seen, body.Length);
            var block = connection.EncodeHeaders([(":status", "200")], [("content-length", "2")]);
            await connection.WriteHeaderBlockAsync(streamId, block, endStream: false);
            await connection.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "ok"u8.ToArray());
        });
        await using var proxy = await StartProxyAsync(origin.Port);
        var before = H1H2SessionlessFastPath.Exchanges;
        var fallbacks = H1H2SessionlessFastPath.Fallbacks;
        var payload = new string('x', H1FlatWireRelay.MaxFlatBodyBytes + 1);
        var request = "POST /big HTTP/1.1\r\nHost: localhost\r\nContent-Length: " + payload.Length + "\r\n\r\n" + payload;
        var exchange = ExchangeAsync(proxy.Port, request);
        var finished = await Task.WhenAny(exchange, Task.Delay(8000));
        Assert.IsTrue(exchange.IsCompleted, "large POST did not finish; fallbacks=" + (H1H2SessionlessFastPath.Fallbacks - fallbacks));
        var response = await exchange;
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(payload.Length, seen);
        Assert.AreEqual(before, H1H2SessionlessFastPath.Exchanges);
        Assert.IsTrue(H1H2SessionlessFastPath.Fallbacks > fallbacks);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task BareLf_IsRejected()
    {
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            await connection.ReadRequestAsync();
        });
        await using var proxy = await StartProxyAsync(origin.Port);
        var before = H1H2SessionlessFastPath.Exchanges;
        var response = await ExchangeAsync(proxy.Port, "GET / HTTP/1.1\nHost: localhost\n\n");
        Assert.IsTrue(response.Status is 400 or 502, "status " + response.Status);
        Assert.AreEqual(before, H1H2SessionlessFastPath.Exchanges);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task GoAway_RetriesIdempotentGet_AndDoesNotReplayPost()
    {
        var gets = 0;
        var posts = 0;
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, headers, _) = await connection.ReadRequestAsync();
                var method = Header(headers, ":method");
                if (method == "POST")
                {
                    Interlocked.Increment(ref posts);
                    await connection.WriteFrameAsync(Http2FrameType.GoAway, 0, 0, new byte[8]);
                    return;
                }

                var n = Interlocked.Increment(ref gets);
                if (n == 1)
                {
                    await connection.WriteFrameAsync(Http2FrameType.GoAway, 0, 0, new byte[8]);
                    return;
                }

                var block = connection.EncodeHeaders([(":status", "200")], [("content-length", "4")]);
                await connection.WriteHeaderBlockAsync(streamId, block, endStream: false);
                await connection.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "retr"u8.ToArray());
            }
        });
        await using var proxy = await StartProxyAsync(origin.Port);
        var get = await ExchangeAsync(proxy.Port, "GET /g HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.AreEqual(200, get.Status);
        Assert.AreEqual("retr", Encoding.ASCII.GetString(get.Body));
        Assert.IsTrue(gets >= 2);

        var post = await ExchangeAsync(proxy.Port, "POST /p HTTP/1.1\r\nHost: localhost\r\nContent-Length: 3\r\n\r\nxyz");
        Assert.AreEqual(502, post.Status);
        Assert.AreEqual(1, posts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task InterimAndTrailers_AreWrittenToTheClient()
    {
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            var (streamId, headers, _) = await connection.ReadRequestAsync();
            var path = Header(headers, ":path");
            if (path == "/hint")
            {
                var hint = connection.EncodeHeaders([(":status", "103")], [("link", "</a>; rel=preload")]);
                await connection.WriteHeaderBlockAsync(streamId, hint, endStream: false);
            }

            var finalHeaders = connection.EncodeHeaders([(":status", "200")], [("content-length", "2")]);
            await connection.WriteHeaderBlockAsync(streamId, finalHeaders, endStream: false);
            await connection.WriteFrameAsync(Http2FrameType.Data, streamId, 0, "hi"u8.ToArray());
            if (path == "/trail")
            {
                var trailers = connection.EncodeHeaders(Array.Empty<(string, string)>(), [("x-trail", "1")]);
                await connection.WriteHeaderBlockAsync(streamId, trailers, endStream: true);
            }
            else
            {
                await connection.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, Array.Empty<byte>());
            }
        });
        await using var proxy = await StartProxyAsync(origin.Port);
        var hint = await ExchangeAsync(proxy.Port, "GET /hint HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.IsTrue(hint.Raw.Contains("103", StringComparison.Ordinal), hint.Raw);
        Assert.IsTrue(hint.Raw.Contains("HTTP/1.1 200", StringComparison.Ordinal), hint.Raw);
        var trail = await ExchangeAsync(proxy.Port, "GET /trail HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.AreEqual(200, trail.Status, trail.Raw);
        Assert.IsTrue(trail.Raw.Contains("chunked", StringComparison.OrdinalIgnoreCase), trail.Raw);
        Assert.IsTrue(trail.Raw.Contains("x-trail", StringComparison.OrdinalIgnoreCase), trail.Raw);
    }

    [TestMethod]
    [Timeout(45_000)]
    public async Task StreamingResponse_AboveInlineThreshold_IsDelivered()
    {
        var length = H1FlatWireRelay.MaxFlatBodyBytes + 1;
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            var (streamId, _, _) = await connection.ReadRequestAsync();
            var block = connection.EncodeHeaders([(":status", "200")], [("content-length", length.ToString())]);
            await connection.WriteHeaderBlockAsync(streamId, block, endStream: false);
            var chunk = new byte[8192];
            var left = length;
            while (left > 0)
            {
                var n = Math.Min(chunk.Length, left);
                var last = n == left;
                await connection.WriteFrameAsync(Http2FrameType.Data, streamId, last ? Http2FrameFlag.EndStream : 0, chunk.AsSpan(0, n).ToArray());
                left -= n;
            }
        });
        await using var proxy = await StartProxyAsync(origin.Port);
        var response = await ExchangeAsync(proxy.Port, "GET /stream HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(length, response.Body.Length);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task RoundRobin_Transforms_ForwardedHeaders_AndAccessLog()
    {
        await using var left = StartOrigin(RespondOk);
        await using var right = StartOrigin(RespondOk);
        var sink = new ListSink();
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = left.Port },
                    new DestinationConfig { Id = "b", Address = "127.0.0.1", Port = right.Port },
                ],
            },
        ]);
        await using var proxy = await StartProxyAsync(left.Port, manager, sink);
        var one = await ExchangeAsync(proxy.Port, "GET /lb HTTP/1.1\r\nHost: app.test\r\n\r\n");
        var two = await ExchangeAsync(proxy.Port, "GET /lb HTTP/1.1\r\nHost: app.test\r\n\r\n");
        Assert.AreEqual(200, one.Status);
        Assert.AreEqual(200, two.Status);
        Assert.IsTrue(one.Raw.Contains("X-Out: yes", StringComparison.OrdinalIgnoreCase) || one.Raw.Contains("x-out: yes", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(1, left.Requests);
        Assert.AreEqual(1, right.Requests);
        Assert.IsTrue(left.SawMark || right.SawMark);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        List<LiteAccessLogRecord> records;
        while (true)
        {
            lock (sink.Records)
                records = sink.Records.ToList();
            if (records.Count >= 2
                && records.Any(r => r.DestinationId == "a")
                && records.Any(r => r.DestinationId == "b"))
                break;
            if (DateTime.UtcNow >= deadline)
                break;
            await Task.Delay(10);
        }
        Assert.IsTrue(records.Count >= 2, $"access records={records.Count}");
        Assert.IsTrue(records.Any(r => r.DestinationId == "a"));
        Assert.IsTrue(records.Any(r => r.DestinationId == "b"));
        Assert.AreEqual("all", records[0].RouteId);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task SubscribedBeforeRequest_UsesSessionPath()
    {
        await using var origin = StartOrigin(RespondOk);
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = true };
        var hits = 0;
        proxy.BeforeRequest += (_, _) =>
        {
            Interlocked.Increment(ref hits);
            return Task.CompletedTask;
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        };
        endpoint.BeforeHttpAuthenticate += (_, e) =>
        {
            e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            e.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            var before = H1H2SessionlessFastPath.Exchanges;
            var response = await ExchangeAsync(endpoint.Port, "GET /s HTTP/1.1\r\nHost: localhost\r\n\r\n");
            Assert.AreEqual(200, response.Status);
            Assert.AreEqual(1, hits);
            Assert.AreEqual(before, H1H2SessionlessFastPath.Exchanges);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConcurrentKeepAliveClients_AllSucceed()
    {
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            for (var i = 0; i < 4; i++)
            {
                var (streamId, _, _) = await connection.ReadRequestAsync();
                var block = connection.EncodeHeaders([(":status", "200")], [("content-length", "1")]);
                await connection.WriteHeaderBlockAsync(streamId, block, endStream: false);
                await connection.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "c"u8.ToArray());
            }
        });
        await using var proxy = await StartProxyAsync(origin.Port);
        var tasks = Enumerable.Range(0, 4).Select(_ => ExchangeAsync(proxy.Port, "GET /c HTTP/1.1\r\nHost: localhost\r\n\r\n")).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.IsTrue(results.All(r => r.Status == 200 && Encoding.ASCII.GetString(r.Body) == "c"));
    }

    [TestMethod]
    [Timeout(45_000)]
    public async Task TransformedRoute_StreamsAResponsePastTheInlineCap()
    {
        var length = (64 * 1024) + 1;
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            var (streamId, _, _) = await connection.ReadRequestAsync();
            var block = connection.EncodeHeaders([(":status", "200")], [("content-length", length.ToString())]);
            await connection.WriteHeaderBlockAsync(streamId, block, endStream: false);
            var chunk = new byte[8192];
            chunk[0] = 0x5A;
            var left = length;
            while (left > 0)
            {
                var n = Math.Min(chunk.Length, left);
                var last = n == left;
                await connection.WriteFrameAsync(Http2FrameType.Data, streamId, last ? Http2FrameFlag.EndStream : 0,
                    chunk.AsSpan(0, n).ToArray());
                left -= n;
            }
        });
        var manager = await OneDestinationAsync(origin.Port);
        await using var proxy = await StartProxyAsync(origin.Port, manager);
        var before = H1H2SessionlessFastPath.Exchanges;
        var fallbacks = H1H2SessionlessFastPath.Fallbacks;
        var response = await ExchangeAsync(proxy.Port, "GET /wide HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.AreEqual(200, response.Status, response.Raw[..Math.Min(response.Raw.Length, 180)]);
        Assert.AreEqual(length, response.Body.Length);
        Assert.AreEqual(0x5A, response.Body[0]);
        Assert.AreEqual(before + 1, H1H2SessionlessFastPath.Exchanges,
            "a transformed response above the inline cap left the fast path; fallbacks=" + (H1H2SessionlessFastPath.Fallbacks - fallbacks));
        Assert.IsTrue(response.Raw.Contains("x-out: yes", StringComparison.OrdinalIgnoreCase), response.Raw[..Math.Min(response.Raw.Length, 400)]);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TransformedRoute_EncodesTrailersAsChunked()
    {
        await using var origin = StartOrigin(async (connection, _) =>
        {
            await connection.SendInitialSettingsAsync();
            var (streamId, _, _) = await connection.ReadRequestAsync();
            var headers = connection.EncodeHeaders([(":status", "200")], [("content-length", "4")]);
            await connection.WriteHeaderBlockAsync(streamId, headers, endStream: false);
            await connection.WriteFrameAsync(Http2FrameType.Data, streamId, 0, "pong"u8.ToArray());
            var trailers = connection.EncodeHeaders(Array.Empty<(string, string)>(), [("x-trail", "yes")]);
            await connection.WriteHeaderBlockAsync(streamId, trailers, endStream: true);
        });
        var manager = await OneDestinationAsync(origin.Port);
        await using var proxy = await StartProxyAsync(origin.Port, manager);
        var before = H1H2SessionlessFastPath.Exchanges;
        var response = await ExchangeAsync(proxy.Port, "GET /trail2 HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.AreEqual(200, response.Status, response.Raw);
        Assert.IsTrue(response.Raw.Contains("pong", StringComparison.Ordinal), response.Raw);
        Assert.IsTrue(response.Raw.Contains("chunked", StringComparison.OrdinalIgnoreCase), response.Raw);
        Assert.IsTrue(response.Raw.Contains("x-trail", StringComparison.OrdinalIgnoreCase), response.Raw);
        Assert.AreEqual(before + 1, H1H2SessionlessFastPath.Exchanges);
    }

    private static async Task<ClusterManager> OneDestinationAsync(int port)
    {
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations = [new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = port }],
            },
        ]);
        return manager;
    }

    private static async Task RespondOk(Http2RawFrame.Connection connection, Origin origin)
    {
        await connection.SendInitialSettingsAsync();
        while (true)
        {
            var (streamId, headers, _) = await connection.ReadRequestAsync();
            Interlocked.Increment(ref origin.Requests);
            if (headers.Any(h => h.Name.Equals("x-mark", StringComparison.OrdinalIgnoreCase) && h.Value == "flat"))
                origin.SawMark = true;
            var block = connection.EncodeHeaders([(":status", "200")], [("content-length", "2"), ("x-origin", "1")]);
            await connection.WriteHeaderBlockAsync(streamId, block, endStream: false);
            await connection.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "ok"u8.ToArray());
        }
    }

    private static Origin StartOrigin(Func<Http2RawFrame.Connection, Origin, Task> handler)
    {
        var origin = new Origin();
        var server = Http2RawOriginServer.CreateCleartext();
        origin.Server = server;
        server.HandleConnection(connection => handler(connection, origin));
        return origin;
    }

    private static async Task<RunningProxy> StartProxyAsync(int originPort, ClusterManager? manager = null, ListSink? sink = null)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = true };
        if (sink != null)
            proxy.LiteAccessLogSink = sink;
        proxy.ForwardedHeaders = new ForwardedHeadersConfig { XForwardedFor = ForwardedHeaderAction.Append };
        if (manager != null)
        {
            proxy.ReverseProxy = new ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "all",
                        ClusterId = "c",
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                        Transforms =
                        [
                            new TransformConfig
                            {
                                Kind = TransformKinds.RequestHeaderSet,
                                Parameters = new Dictionary<string, string> { ["name"] = "X-Mark", ["value"] = "flat" },
                            },
                            new TransformConfig
                            {
                                Kind = TransformKinds.RequestHeaderRemove,
                                Parameters = new Dictionary<string, string> { ["name"] = "X-Drop" },
                            },
                            new TransformConfig
                            {
                                Kind = TransformKinds.ResponseHeaderSet,
                                Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = "yes" },
                            },
                        ],
                    },
                ],
                ClusterManager = manager,
                RouteMatcher = new RouteMatcher(),
                LoadBalancer = new LoadBalancer(),
                TransformEngine = new TransformEngine(),
            };
        }

        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };
        endpoint.BeforeHttpAuthenticate += (_, e) =>
        {
            e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            e.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return new RunningProxy(proxy, endpoint.Port);
    }

    private static Task<(int Status, byte[] Body, string Raw)> ExchangeAsync(int port, string request)
    {
        return ExchangeCoreAsync(port, null, request);
    }

    private static Task<(int Status, byte[] Body, string Raw)> ExchangeOnAsync(NetworkStream stream, string request)
    {
        return ExchangeCoreAsync(0, stream, request);
    }

    private static async Task<(int Status, byte[] Body, string Raw)> ExchangeCoreAsync(int port, NetworkStream? open, string request)
    {
        TcpClient? tcp = null;
        var stream = open;
        if (stream == null)
        {
            tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            stream = tcp.GetStream();
        }

        try
        {
            var bytes = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(bytes);
            var buffer = new MemoryStream();
            var temp = new byte[8192];
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (stream.DataAvailable || buffer.Length == 0)
                {
                    var read = await stream.ReadAsync(temp);
                    if (read == 0)
                        break;
                    buffer.Write(temp, 0, read);
                }

                if (TryParse(buffer.GetBuffer(), (int)buffer.Length, out var status, out var body, out var headerLength, out var complete))
                {
                    if (!complete)
                    {
                        await Task.Delay(5);
                        continue;
                    }

                    var raw = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                    return (status, body, raw);
                }

                await Task.Delay(5);
            }

            throw new TimeoutException("client response was incomplete");
        }
        finally
        {
            tcp?.Dispose();
        }
    }

    private static bool TryParse(byte[] data, int length, out int status, out byte[] body, out int headerLength, out bool complete)
    {
        status = 0;
        body = Array.Empty<byte>();
        headerLength = 0;
        complete = false;
        var head = -1;
        for (var i = 0; i + 3 < length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                head = i;
                break;
            }
        }

        if (head < 0)
            return false;
        headerLength = head + 4;
        var text = Encoding.ASCII.GetString(data, 0, head);
        var line = text.Split("\r\n")[0];
        var parts = line.Split(' ');
        status = parts.Length > 1 && int.TryParse(parts[1], out var code) ? code : 0;
        if (status is >= 100 and < 200)
        {
            return TryParse(data.AsSpan(headerLength).ToArray(), length - headerLength, out status, out body, out var next, out complete)
                   && (headerLength += next) >= 0;
        }

        var contentLength = -1;
        var chunked = text.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
                      && text.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        foreach (var header in text.Split("\r\n").Skip(1))
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(header.AsSpan("Content-Length:".Length).Trim(), out var parsed))
                contentLength = parsed;
        }

        if (chunked)
        {
            var tail = Encoding.ASCII.GetString(data, headerLength, length - headerLength);
            var zero = tail.IndexOf("\r\n0\r\n", StringComparison.Ordinal);
            complete = zero >= 0 && tail.IndexOf("\r\n\r\n", zero + 3, StringComparison.Ordinal) >= 0;
            body = Array.Empty<byte>();
            return true;
        }

        if (contentLength < 0)
        {
            complete = true;
            body = Array.Empty<byte>();
            return true;
        }

        if (length - headerLength < contentLength)
        {
            complete = false;
            return true;
        }

        body = new byte[contentLength];
        Buffer.BlockCopy(data, headerLength, body, 0, contentLength);
        complete = true;
        return true;
    }

    private static string? Header(List<(string Name, string Value)> headers, string name) =>
        headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private sealed class ListSink : ILiteAccessLogSink
    {
        public List<LiteAccessLogRecord> Records { get; } = new();

        public void Record(in LiteAccessLogRecord record)
        {
            lock (Records) Records.Add(record);
        }
    }

    private sealed class Origin : IAsyncDisposable
    {
        public Http2RawOriginServer Server = null!;
        public int Port => Server.Port;
        public int Requests;
        public bool SawMark;

        public ValueTask DisposeAsync()
        {
            Server.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RunningProxy : IAsyncDisposable
    {
        private readonly ProxyServer proxy;
        public int Port { get; }
        public int BeforeHits { get; }

        public RunningProxy(ProxyServer proxy, int port)
        {
            this.proxy = proxy;
            Port = port;
        }

        public ValueTask DisposeAsync()
        {
            proxy.Stop();
            proxy.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
