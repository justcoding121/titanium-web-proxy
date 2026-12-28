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
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.TestKit.Shared;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Transforms;
using Encoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Session-less H2→H1 reverse path: method coverage, the 64 KiB body boundary, load balancing,
///     header edits, a stale pooled socket, multiplexed reset, and a slow client window.
/// </summary>
[TestClass]
[DoNotParallelize]
public class H2H1SessionlessFastPathTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task FastPath_Methods_SmallBodies_AndBoundaryFallback()
    {
        await using var origin = new Origin();
        await using var started = await StartAsync(origin.Port);
        using var client = CreateClient();
        var url = "https://127.0.0.1:" + started.Port;

        Assert.AreEqual("GET", await Text(client, new HttpRequestMessage(HttpMethod.Get, url + "/g")));
        Assert.AreEqual("DELETE", await Text(client, new HttpRequestMessage(HttpMethod.Delete, url + "/d")));
        Assert.AreEqual("OPTIONS", await Text(client, new HttpRequestMessage(HttpMethod.Options, url + "/o")));

        using (var head = await client.SendAsync(H2(HttpMethod.Head, url + "/h")))
        {
            Assert.AreEqual(HttpStatusCode.OK, head.StatusCode);
            Assert.AreEqual(0, (await head.Content.ReadAsByteArrayAsync()).Length);
        }

        var small = new byte[32];
        small.AsSpan().Fill((byte)'p');
        Assert.AreEqual(Encoding.ASCII.GetString(small), await Text(client, new HttpRequestMessage(HttpMethod.Post, url + "/p")
        {
            Content = new ByteArrayContent(small),
        }));
        var put = Encoding.ASCII.GetBytes("put-body");
        Assert.AreEqual("put-body", await Text(client, new HttpRequestMessage(HttpMethod.Put, url + "/u")
        {
            Content = new ByteArrayContent(put),
        }));

        var before = started.Server.SessionlessH2H1Requests;
        var exact = new byte[65536];
        exact.AsSpan().Fill((byte)'a');
        using (var response = await client.SendAsync(H2(HttpMethod.Post, url + "/exact", exact)))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(65536, (await response.Content.ReadAsByteArrayAsync()).Length);
        }

        Assert.IsTrue(started.Server.SessionlessH2H1Requests > before);

        var fallbackBefore = started.Server.SessionlessH2H1Requests;
        var over = new byte[65537];
        using (var response = await client.SendAsync(H2(HttpMethod.Post, url + "/over", over)))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(65537, (await response.Content.ReadAsByteArrayAsync()).Length);
        }

        Assert.IsTrue(started.Server.SessionlessH2H1Requests > fallbackBefore);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FastPath_MatchesTier2_ForGetHeadAndSmallPost()
    {
        await using var origin = new Origin();
        await using var fast = await StartAsync(origin.Port);
        await using var slow = await StartAsync(origin.Port, intercept: true);
        using var fastClient = CreateClient();
        using var slowClient = CreateClient();
        var body = new byte[128];
        body.AsSpan().Fill((byte)'z');

        foreach (var path in new[] { "/eq-get", "/eq-head" })
        {
            var method = path.EndsWith("head", StringComparison.Ordinal) ? HttpMethod.Head : HttpMethod.Get;
            var left = await Send(fastClient, fast.Port, method, path, null);
            var right = await Send(slowClient, slow.Port, method, path, null);
            Assert.AreEqual(right.Status, left.Status);
            CollectionAssert.AreEqual(right.Body, left.Body);
        }

        var postLeft = await Send(fastClient, fast.Port, HttpMethod.Post, "/eq-post", body);
        var postRight = await Send(slowClient, slow.Port, HttpMethod.Post, "/eq-post", body);
        Assert.AreEqual(postRight.Status, postLeft.Status);
        CollectionAssert.AreEqual(postRight.Body, postLeft.Body);
        Assert.IsTrue(fast.Server.SessionlessH2H1Requests > 0);
        Assert.AreEqual(HttpVersion.Version20, postLeft.Version);
        Assert.AreEqual(0, slow.Server.SessionlessH2H1Requests);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FastPath_Chunked_NoContent_NotModified_Interim_AndStreamingBody()
    {
        await using var origin = new Origin
        {
            Reply = request =>
            {
                if (request.Contains("GET /chunked ", StringComparison.Ordinal))
                    return Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
                if (request.Contains("GET /empty ", StringComparison.Ordinal))
                    return Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\n\r\n");
                if (request.Contains("GET /cached ", StringComparison.Ordinal))
                    return Encoding.ASCII.GetBytes("HTTP/1.1 304 Not Modified\r\nETag: \"v\"\r\n\r\n");
                if (request.Contains("GET /hints ", StringComparison.Ordinal))
                    return Encoding.ASCII.GetBytes(
                        "HTTP/1.1 103 Early Hints\r\nLink: </a>; rel=preload\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nhint");
                if (request.Contains("GET /stream ", StringComparison.Ordinal))
                {
                    var payload = new byte[70_000];
                    payload.AsSpan().Fill((byte)'s');
                    var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 70000\r\n\r\n");
                    var all = new byte[head.Length + payload.Length];
                    head.CopyTo(all, 0);
                    payload.CopyTo(all, head.Length);
                    return all;
                }

                if (request.Contains("GET /eof ", StringComparison.Ordinal))
                    return Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nbye");
                return Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
            },
        };
        await using var started = await StartAsync(origin.Port);
        using var client = CreateClient();
        var url = "https://127.0.0.1:" + started.Port;

        Assert.AreEqual("hello", await Text(client, new HttpRequestMessage(HttpMethod.Get, url + "/chunked")));
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.SendAsync(H2(HttpMethod.Get, url + "/empty"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotModified, (await client.SendAsync(H2(HttpMethod.Get, url + "/cached"))).StatusCode);
        Assert.AreEqual("hint", await Text(client, new HttpRequestMessage(HttpMethod.Get, url + "/hints")));
        using (var streamed = await client.SendAsync(H2(HttpMethod.Get, url + "/stream")))
            Assert.AreEqual(70_000, (await streamed.Content.ReadAsByteArrayAsync()).Length);
        Assert.AreEqual("bye", await Text(client, new HttpRequestMessage(HttpMethod.Get, url + "/eof")));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FastPath_LoadBalancer_Transforms_ForwardedHeaders_AndAccessLog()
    {
        await using var left = new Origin();
        await using var right = new Origin();
        var sink = new ListSink();
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c1",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations =
                [
                    new DestinationConfig { Id = "d0", Address = "127.0.0.1", Port = left.Port },
                    new DestinationConfig { Id = "d1", Address = "127.0.0.1", Port = right.Port },
                ],
            },
        ]);
        await using var started = await StartAsync(left.Port, manager: manager, sink: sink, forwarded: true, transforms: true);
        using var client = CreateClient();
        var url = "https://127.0.0.1:" + started.Port;
        await Text(client, new HttpRequestMessage(HttpMethod.Get, url + "/lb"));
        await Text(client, new HttpRequestMessage(HttpMethod.Get, url + "/lb"));

        Assert.AreEqual(1, left.Requests.Count);
        Assert.AreEqual(1, right.Requests.Count);
        Assert.IsTrue(left.Requests[0].Contains("X-Mark: flat", StringComparison.Ordinal));
        Assert.IsTrue(left.Requests[0].Contains("X-Forwarded-For:", StringComparison.Ordinal));
        Assert.IsTrue(right.Requests[0].Contains("X-Mark: flat", StringComparison.Ordinal));

        // The response frames are queued before FinishExchange records the access
        // log, so the client can observe both bodies while the second record is
        // still on its way. Round-robin selection happens before those frames.
        LiteAccessLogRecord[] records = [];
        await Wait.UntilAsync(
            () =>
            {
                records = sink.Snapshot();
                return records.Length >= 2;
            },
            "both load-balanced requests are in the access log",
            () => "records=" + sink.Snapshot().Length,
            TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, records.Length);
        Assert.AreEqual(200, records[0].StatusCode);
        Assert.AreEqual("c1", records[0].ClusterId);
        Assert.IsTrue(records[0].DestinationId is "d0" or "d1");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FastPath_RetriesStaleGet_AndDoesNotReplayPost()
    {
        await using var origin = new Origin { DropNext = 1 };
        await using var started = await StartAsync(origin.Port);
        using var client = CreateClient();
        var url = "https://127.0.0.1:" + started.Port;

        Assert.AreEqual("GET", await Text(client, new HttpRequestMessage(HttpMethod.Get, url + "/retry")));
        Assert.AreEqual(2, origin.Requests.Count);

        origin.DropNext = 1;
        using var post = await client.SendAsync(H2(HttpMethod.Post, url + "/once", "xyz"u8.ToArray()));
        Assert.AreEqual(HttpStatusCode.BadGateway, post.StatusCode);
        var posts = 0;
        foreach (var request in origin.Requests)
        {
            if (request.StartsWith("POST ", StringComparison.Ordinal))
                posts++;
        }

        Assert.AreEqual(1, posts);
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task FastPath_MultiplexedKeepAliveRecycle_HasZeroErrors()
    {
        await using var origin = new Origin { RecycleEvery = 50 };
        await using var started = await StartAsync(origin.Port);
        var before = H2H1SessionlessFastPath.FastRequests;
        const int connections = 16;
        const int perConnection = 200;
        // Every request may need its own origin connection. Windows queues about 200 connections that are not yet accepted
        // and refuses the rest, which the proxy correctly answers with 502. 16 x 8 stays below that queue.
        const int inFlight = 8;
        Errors = 0;
        FirstError = null;
        var tasks = new Task[connections];
        for (var connection = 0; connection < connections; connection++)
        {
            var port = started.Port;
            tasks[connection] = Task.Run(async () =>
            {
                using var client = CreateMultiplexClient(90);
                var url = "https://127.0.0.1:" + port + "/keep";
                for (var start = 0; start < perConnection; start += inFlight)
                {
                    var batch = new Task[Math.Min(inFlight, perConnection - start)];
                    for (var i = 0; i < batch.Length; i++)
                        batch[i] = ExchangeAsync(client, url);
                    await Task.WhenAll(batch);
                }
            });
        }

        await Task.WhenAll(tasks);
        Assert.AreEqual(0, Errors, FirstError);
        Assert.IsTrue(H2H1SessionlessFastPath.FastRequests > before);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FastPath_ResetDoesNotCorruptSibling_AndSlowWindowHoldsTheBody()
    {
        await using var origin = new Origin
        {
            Reply = request =>
            {
                if (request.Contains("GET /slow ", StringComparison.Ordinal))
                {
                    var payload = new byte[20_000];
                    payload.AsSpan().Fill((byte)'w');
                    var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 20000\r\n\r\n");
                    var all = new byte[head.Length + payload.Length];
                    head.CopyTo(all, 0);
                    payload.CopyTo(all, head.Length);
                    return all;
                }

                return Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
            },
        };
        await using var started = await StartAsync(origin.Port);
        using var raw = await Http2RawClient.ConnectDirectAsync(started.Port, "localhost");
        var encoder = new Encoder(4096);
        var first = Http2RawFrame.EncodeHeaderBlock(encoder,
            new[] { (":method", "GET"), (":scheme", "https"), (":authority", "127.0.0.1"), (":path", "/reset") },
            Array.Empty<(string, string)>());
        var second = Http2RawFrame.EncodeHeaderBlock(encoder,
            new[] { (":method", "GET"), (":scheme", "https"), (":authority", "127.0.0.1"), (":path", "/sibling") },
            Array.Empty<(string, string)>());
        await raw.Connection.WriteHeaderBlockAsync(1, first, true);
        await raw.Connection.WriteFrameAsync(Http2FrameType.RstStream, 1, 0, new byte[4]);
        await raw.Connection.WriteHeaderBlockAsync(3, second, true);
        var sibling = await raw.Connection.ReadHeadersOrRstAsync(3);
        Assert.AreEqual(Http2ErrorCode.NoError, sibling.ErrorCode);
        Assert.AreEqual("200", Header(sibling.Headers, ":status"));

        await raw.Connection.WriteFrameAsync(Http2FrameType.Settings, 0, 0, SettingsWindow(8192));
        var slow = Http2RawFrame.EncodeHeaderBlock(encoder,
            new[] { (":method", "GET"), (":scheme", "https"), (":authority", "127.0.0.1"), (":path", "/slow") },
            Array.Empty<(string, string)>());
        await raw.Connection.WriteHeaderBlockAsync(5, slow, true);
        var got = 0;
        var reader = Task.Run(async () =>
        {
            while (Volatile.Read(ref got) < 20_000)
            {
                var frame = await raw.Connection.ReadFrameAsync();
                if (frame.Type == Http2FrameType.Data && frame.StreamId == 5)
                    Interlocked.Add(ref got, frame.Payload.Length);
                if (frame.Type == Http2FrameType.RstStream && frame.StreamId == 5)
                    return;
            }
        });
        await Task.Delay(400);
        var held = Volatile.Read(ref got);
        Assert.IsTrue(held < 20_000, "A short client window must hold the rest of the body. Got " + held);
        await raw.Connection.WriteFrameAsync(Http2FrameType.WindowUpdate, 5, 0, Window(65535));
        await raw.Connection.WriteFrameAsync(Http2FrameType.WindowUpdate, 0, 0, Window(65535));
        var finished = await Task.WhenAny(reader, Task.Delay(5000));
        Assert.AreEqual(reader, finished, "The remainder of the body did not arrive after WINDOW_UPDATE.");
        await reader;
        Assert.AreEqual(20_000, Volatile.Read(ref got));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FastPath_ChunkedResponse_EmitsFirstSmallChunkBeforeBodyIsFull()
    {
        await using var origin = new Origin
        {
            Reply = _ => Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n" +
                "c\r\ndata: ping\n\n\r\n"),
        };
        await using var started = await StartAsync(origin.Port);
        using var raw = await Http2RawClient.ConnectDirectAsync(started.Port, "localhost");
        var encoder = new Encoder(4096);
        var block = Http2RawFrame.EncodeHeaderBlock(encoder,
            new[] { (":method", "GET"), (":scheme", "https"), (":authority", "127.0.0.1"), (":path", "/sse") },
            Array.Empty<(string, string)>());
        await raw.Connection.WriteHeaderBlockAsync(1, block, endStream: true);
        var headers = await raw.Connection.ReadHeadersOrRstAsync(1);
        Assert.AreEqual("200", Header(headers.Headers, ":status"));

        var body = new MemoryStream();
        var firstData = Task.Run(async () =>
        {
            while (true)
            {
                var frame = await raw.Connection.ReadFrameAsync();
                if (frame.Type == Http2FrameType.Data && frame.StreamId == 1)
                {
                    lock (body)
                        body.Write(frame.Payload, 0, frame.Payload.Length);
                    if (Encoding.UTF8.GetString(body.ToArray()).Contains("data: ping"))
                        return (string?)null;
                }
                else if (frame.Type == Http2FrameType.RstStream && frame.StreamId == 1)
                {
                    return "stream reset before the first chunk";
                }
            }
        });
        var done = await Task.WhenAny(firstData, Task.Delay(500));
        Assert.AreEqual(firstData, done,
            "first SSE chunk was not forwarded within 500 ms; the chunked relay buffers until 64 KiB or EOF");
        Assert.IsNull(await firstData);
    }

    private static async Task<string> Text(HttpClient client, HttpRequestMessage message)
    {
        message.Version = HttpVersion.Version20;
        message.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        using var response = await client.SendAsync(message);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(HttpVersion.Version20, response.Version);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<(HttpStatusCode Status, byte[] Body, Version Version)> Send(
        HttpClient client, int port, HttpMethod method, string path, byte[]? body)
    {
        var message = new HttpRequestMessage(method, "https://127.0.0.1:" + port + path)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        if (body != null)
            message.Content = new ByteArrayContent(body);
        using var response = await client.SendAsync(message);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Version);
    }

    private static string Header(List<(string Name, string Value)>? headers, string name)
    {
        if (headers == null)
            return string.Empty;
        foreach (var header in headers)
        {
            if (header.Name == name)
                return header.Value;
        }

        return string.Empty;
    }

    private static byte[] SettingsWindow(int window)
    {
        var payload = new byte[6];
        payload[0] = 0;
        payload[1] = 4;
        payload[2] = (byte)((window >> 24) & 0xff);
        payload[3] = (byte)((window >> 16) & 0xff);
        payload[4] = (byte)((window >> 8) & 0xff);
        payload[5] = (byte)(window & 0xff);
        return payload;
    }

    private static byte[] Window(int increment)
    {
        var payload = new byte[4];
        payload[0] = (byte)((increment >> 24) & 0x7f);
        payload[1] = (byte)((increment >> 16) & 0xff);
        payload[2] = (byte)((increment >> 8) & 0xff);
        payload[3] = (byte)(increment & 0xff);
        return payload;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FastPath_Early64K_StreamsUnknownLengthAndKeepsTheConnection()
    {
        var payload = new byte[65536];
        payload.AsSpan().Fill((byte)'Q');
        payload[0] = (byte)'A';
        payload[^1] = (byte)'Z';
        using var origin = new EarlyH1Origin();
        await origin.Start();
        await using var started = await StartAsync(origin.Port);
        using var raw = await Http2RawClient.ConnectDirectAsync(started.Port, "localhost");
        var before = H2H1SessionlessFastPath.FastRequests;
        var encoder = new Encoder(4096);
        var block = Http2RawFrame.EncodeHeaderBlock(encoder,
            new[] { (":method", "POST"), (":scheme", "https"), (":authority", "localhost"), (":path", "/early") },
            Array.Empty<(string, string)>());
        await raw.Connection.WriteHeaderBlockAsync(1, block, false);
        await raw.Connection.WriteFrameAsync(Http2FrameType.Data, 1, 0, payload.AsSpan(0, 8192).ToArray());

        var headers = await raw.Connection.ReadHeadersOrRstAsync(1).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(Http2ErrorCode.NoError, headers.ErrorCode);
        Assert.AreEqual("200", Header(headers.Headers, ":status"));

        var offset = 8192;
        while (offset < payload.Length)
        {
            var count = Math.Min(16384, payload.Length - offset);
            var last = offset + count == payload.Length;
            await raw.Connection.WriteFrameAsync(Http2FrameType.Data, 1,
                last ? Http2FrameFlag.EndStream : 0, payload.AsSpan(offset, count).ToArray());
            offset += count;
        }
        var until = DateTime.UtcNow.AddSeconds(5);
        while (origin.BodyLength < payload.Length && DateTime.UtcNow < until)
            await Task.Delay(10);
        Assert.AreEqual(payload.Length, origin.BodyLength);
        Assert.AreEqual((byte)'A', origin.First);
        Assert.AreEqual((byte)'Z', origin.Last);
        Assert.IsTrue(H2H1SessionlessFastPath.FastRequests > before);

        var text = new StringBuilder();
        while (true)
        {
            var frame = await raw.Connection.ReadFrameAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (frame.Type == Http2FrameType.RstStream && frame.StreamId == 1)
                Assert.Fail("response stream was reset");
            if (frame.Type != Http2FrameType.Data || frame.StreamId != 1)
                continue;
            text.Append(Encoding.ASCII.GetString(frame.Payload));
            if ((frame.Flags & Http2FrameFlag.EndStream) != 0)
                break;
        }

        Assert.AreEqual("pong", text.ToString());

        var next = Http2RawFrame.EncodeHeaderBlock(encoder,
            new[] { (":method", "GET"), (":scheme", "https"), (":authority", "localhost"), (":path", "/next") },
            Array.Empty<(string, string)>());
        await raw.Connection.WriteHeaderBlockAsync(3, next, true);
        var nextHeaders = await raw.Connection.ReadHeadersOrRstAsync(3).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(Http2ErrorCode.NoError, nextHeaders.ErrorCode);
        Assert.AreEqual("200", Header(nextHeaders.Headers, ":status"));
        var nextBody = new StringBuilder();
        while (true)
        {
            var frame = await raw.Connection.ReadFrameAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (frame.Type != Http2FrameType.Data || frame.StreamId != 3)
                continue;
            nextBody.Append(Encoding.ASCII.GetString(frame.Payload));
            if ((frame.Flags & Http2FrameFlag.EndStream) != 0)
                break;
        }

        Assert.AreEqual("next", nextBody.ToString());
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FastPath_EarlyPost_ResetsWhenTheOriginCloses()
    {
        using var origin = new EarlyH1Origin();
        await origin.Start();
        await using var started = await StartAsync(origin.Port);
        using var raw = await Http2RawClient.ConnectDirectAsync(started.Port, "localhost");
        var encoder = new Encoder(4096);
        var block = Http2RawFrame.EncodeHeaderBlock(encoder,
            new[] { (":method", "POST"), (":scheme", "https"), (":authority", "localhost"), (":path", "/drop") },
            Array.Empty<(string, string)>());
        await raw.Connection.WriteHeaderBlockAsync(1, block, false);
        await raw.Connection.WriteFrameAsync(Http2FrameType.Data, 1, 0, new byte[64]);
        var headers = await raw.Connection.ReadHeadersOrRstAsync(1).WaitAsync(TimeSpan.FromSeconds(8));
        var failed = headers.ErrorCode != Http2ErrorCode.NoError
            || string.Equals(Header(headers.Headers, ":status"), "502", StringComparison.Ordinal);
        Assert.IsTrue(failed);
    }

    private static HttpRequestMessage H2(HttpMethod method, string url, byte[]? body = null)
    {
        var message = new HttpRequestMessage(method, url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        if (body != null)
            message.Content = new ByteArrayContent(body);
        return message;
    }

    private static HttpClient CreateClient() => CreateMultiplexClient();

    private static async Task ExchangeAsync(HttpClient client, string url)
    {
        try
        {
            using var response = await client.SendAsync(H2(HttpMethod.Get, url));
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.OK || body != "GET" || response.Version != HttpVersion.Version20)
            {
                Interlocked.Increment(ref Errors);
                Interlocked.CompareExchange(ref FirstError, (int)response.StatusCode + " " + body, null);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref Errors);
            Interlocked.CompareExchange(ref FirstError, ex.GetType().Name + ": " + ex.Message, null);
        }
    }

    private static int Errors;
    private static string? FirstError;

    private static HttpClient CreateMultiplexClient(int timeoutSeconds = 20) =>
        new(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            EnableMultipleHttp2Connections = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null },
        })
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

    private static async Task<Started> StartAsync(
        int originPort,
        bool intercept = false,
        ClusterManager? manager = null,
        ListSink? sink = null,
        bool forwarded = false,
        bool transforms = false)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = true };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = TestCertificateAuthority.Validate(args.Certificate, args.SslPolicyErrors);
            return Task.CompletedTask;
        };
        if (intercept)
            proxy.BeforeRequest += (_, _) => Task.CompletedTask;
        if (sink != null)
            proxy.LiteAccessLogSink = sink;
        if (forwarded)
            proxy.ForwardedHeaders = new ForwardedHeadersConfig { XForwardedFor = ForwardedHeaderAction.Append };
        if (manager != null)
        {
            proxy.ReverseProxy = new ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "r",
                        ClusterId = "c1",
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                        Transforms = transforms
                            ?
                            [
                                new TransformConfig
                                {
                                    Kind = TransformKinds.RequestHeaderSet,
                                    Parameters = new Dictionary<string, string> { ["name"] = "X-Mark", ["value"] = "flat" },
                                },
                                new TransformConfig
                                {
                                    Kind = TransformKinds.ResponseHeaderSet,
                                    Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = "yes" },
                                },
                            ]
                            : null,
                    },
                ],
                ClusterManager = manager,
                RouteMatcher = new RouteMatcher(),
                LoadBalancer = new LoadBalancer(),
                TransformEngine = new TransformEngine(),
            };
        }

        var tls = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };
        tls.BeforeSslAuthenticate += (_, e) =>
        {
            e.DecryptSsl = true;
            e.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            e.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(tls);
        proxy.Start();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Titanium.Web.Proxy")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => { });
        listener.SetMeasurementEventCallback<int>((_, _, _, _) => { });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { });
        listener.Start();
        return new Started(proxy, tls, listener);
    }

    private sealed class Started(ProxyServer server, TransparentProxyEndPoint tls, MeterListener listener) : IAsyncDisposable
    {
        public ProxyServer Server { get; } = server;
        public int Port => tls.Port;

        public async ValueTask DisposeAsync()
        {
            listener.Dispose();
            if (Server.ProxyRunning)
                await Server.StopAsync();
            Server.Dispose();
        }
    }

    private sealed class ListSink : ILiteAccessLogSink
    {
        private readonly object _gate = new();
        private readonly List<LiteAccessLogRecord> _records = new();

        public void Record(in LiteAccessLogRecord record)
        {
            lock (_gate)
                _records.Add(record);
        }

        public LiteAccessLogRecord[] Snapshot()
        {
            lock (_gate)
                return _records.ToArray();
        }
    }

    private sealed class EarlyH1Origin : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public int Port { get; private set; }
        public int BodyLength { get; private set; }
        public byte First { get; private set; }
        public byte Last { get; private set; }

        public Task Start()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var owned = client;
            await using var stream = client.GetStream();
            var pending = new MemoryStream();
            var scratch = new byte[8192];
            while (!_stop.IsCancellationRequested)
            {
                while (IndexOf(pending, "\r\n\r\n"u8) < 0)
                {
                    var n = await stream.ReadAsync(scratch);
                    if (n == 0)
                        return;
                    pending.Write(scratch, 0, n);
                }

                var raw = pending.GetBuffer();
                var headEnd = IndexOf(pending, "\r\n\r\n"u8);
                var head = Encoding.ASCII.GetString(raw, 0, headEnd);
                var path = head.Split(' ', 3)[1];
                Drop(pending, headEnd + 4);
                if (path == "/drop")
                    return;
                if (path == "/next")
                {
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nnext"u8.ToArray());
                    await stream.FlushAsync();
                    continue;
                }

                var chunked = head.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase);
                var replied = false;
                if (!chunked)
                {
                    var length = HeaderInt(head, "Content-Length:");
                    var got = 0;
                    while (got < length)
                    {
                        var take = await PullAsync(stream, pending, scratch, Math.Min(8192, length - got));
                        if (take <= 0)
                            return;
                        Note(pending.GetBuffer(), take);
                        Drop(pending, take);
                        got += take;
                        if (!replied && got >= 8192)
                        {
                            replied = true;
                            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\npong"u8.ToArray());
                            await stream.FlushAsync();
                        }
                    }
                }
                else
                {
                    var payload = 0;
                    while (true)
                    {
                        var line = await ReadLineAsync(stream, pending, scratch);
                        if (line == null)
                            return;
                        var sizeText = line;
                        var semi = sizeText.IndexOf(';');
                        if (semi >= 0)
                            sizeText = sizeText[..semi];
                        var size = Convert.ToInt32(sizeText.Trim(), 16);
                        if (size == 0)
                        {
                            await ReadLineAsync(stream, pending, scratch);
                            break;
                        }

                        while (pending.Length < size)
                        {
                            var n = await stream.ReadAsync(scratch);
                            if (n == 0)
                                return;
                            pending.Write(scratch, 0, n);
                        }

                        Note(pending.GetBuffer(), size);
                        Drop(pending, size);
                        payload += size;
                        if (await ReadLineAsync(stream, pending, scratch) == null)
                            return;
                        if (!replied && payload >= 8192)
                        {
                            replied = true;
                            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\npong"u8.ToArray());
                            await stream.FlushAsync();
                        }
                    }
                }
            }
        }

        private void Note(byte[] data, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (BodyLength == 0)
                    First = data[i];
                Last = data[i];
                BodyLength++;
            }
        }

        private static async Task<int> PullAsync(NetworkStream stream, MemoryStream pending, byte[] scratch, int count)
        {
            while (pending.Length < count)
            {
                var n = await stream.ReadAsync(scratch);
                if (n == 0)
                    return 0;
                pending.Write(scratch, 0, n);
            }

            return count;
        }

        private static async Task<string?> ReadLineAsync(NetworkStream stream, MemoryStream pending, byte[] scratch)
        {
            while (IndexOf(pending, "\r\n"u8) < 0)
            {
                var n = await stream.ReadAsync(scratch);
                if (n == 0)
                    return null;
                pending.Write(scratch, 0, n);
            }

            var end = IndexOf(pending, "\r\n"u8);
            var text = Encoding.ASCII.GetString(pending.GetBuffer(), 0, end);
            Drop(pending, end + 2);
            return text;
        }

        private static int HeaderInt(string head, string name)
        {
            var at = head.IndexOf(name, StringComparison.OrdinalIgnoreCase);
            var start = at + name.Length;
            var end = head.IndexOf('\r', start);
            return int.Parse(head.AsSpan(start, end - start).Trim());
        }

        private static int IndexOf(MemoryStream data, ReadOnlySpan<byte> needle) =>
            data.GetBuffer().AsSpan(0, (int)data.Length).IndexOf(needle);

        private static void Drop(MemoryStream window, int count)
        {
            var rest = (int)window.Length - count;
            if (rest > 0)
                Buffer.BlockCopy(window.GetBuffer(), count, window.GetBuffer(), 0, rest);
            window.SetLength(Math.Max(0, rest));
        }
    }

    private sealed class Origin : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public List<string> Requests { get; } = new();
        public int Port { get; }
        public Func<string, byte[]> Reply { get; set; } = static _ =>
            Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        public int DropNext;
        public int RecycleEvery;

        public Origin()
        {
            Reply = request =>
            {
                var method = request.Split(' ')[0];
                var body = method is "POST" or "PUT" ? BodyOf(request) : method;
                var bytes = Encoding.ASCII.GetBytes(body);
                var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + bytes.Length + "\r\n\r\n");
                var all = new byte[head.Length + bytes.Length];
                head.CopyTo(all, 0);
                bytes.CopyTo(all, head.Length);
                return all;
            };
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoop();
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            return ValueTask.CompletedTask;
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch
                {
                    break;
                }

                _ = Serve(client);
            }
        }

        private async Task Serve(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            var buffer = new byte[256 * 1024];
            var filled = 0;
            var served = 0;
            while (!_stop.IsCancellationRequested)
            {
                var end = HeaderEnd(buffer, filled);
                while (end < 0)
                {
                    if (filled >= buffer.Length)
                        return;
                    var n = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled));
                    if (n == 0)
                        return;
                    filled += n;
                    end = HeaderEnd(buffer, filled);
                }

                var headerLength = end + 4;
                var text = Encoding.ASCII.GetString(buffer, 0, Math.Min(filled, headerLength + ContentLength(buffer, headerLength, filled)));
                var bodyLength = ContentLengthOf(text);
                while (filled < headerLength + bodyLength)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled));
                    if (n == 0)
                        return;
                    filled += n;
                }

                var request = Encoding.ASCII.GetString(buffer, 0, headerLength + bodyLength);
                lock (Requests)
                    Requests.Add(request);
                if (Interlocked.Decrement(ref DropNext) >= 0)
                    return;

                var response = Reply(request);
                await stream.WriteAsync(response);
                served++;
                if (response.AsSpan().IndexOf("Connection: close"u8) >= 0
                    || (RecycleEvery > 0 && served % RecycleEvery == 0))
                    return;
                var used = headerLength + bodyLength;
                Buffer.BlockCopy(buffer, used, buffer, 0, filled - used);
                filled -= used;
            }
        }

        private static int HeaderEnd(byte[] buffer, int length)
        {
            for (var i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                    return i;
            }

            return -1;
        }

        private static int ContentLength(byte[] buffer, int headerLength, int filled) =>
            ContentLengthOf(Encoding.ASCII.GetString(buffer, 0, Math.Min(filled, headerLength)));

        private static int ContentLengthOf(string header)
        {
            const string token = "Content-Length:";
            var at = header.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                return 0;
            var start = at + token.Length;
            var end = header.IndexOf('\r', start);
            return int.Parse(header.AsSpan(start, end - start).Trim());
        }

        private static string BodyOf(string request)
        {
            var at = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return at < 0 ? string.Empty : request[(at + 4)..];
        }
    }
}
