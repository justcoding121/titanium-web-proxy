#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Transforms;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Session-less H3 fast path: direct HPACK to QPACK, small POST/PUT, flat load balancing.
/// </summary>
[DoNotParallelize]
[TestClass]
public class H3FastPathCommit6Tests
{
    private static void RequireQuic()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task H3ToH2_DirectQpack_StripsHopHeaders_AppliesTransform_AndForwardsTrailers()
    {
        RequireQuic();
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, _, _) = await conn.ReadRequestAsync();
                var headers = conn.EncodeHeaders(
                    [(":status", "200")],
                    [
                        ("content-type", "text/plain"),
                        ("content-length", "4"),
                        ("etag", "\"keep\""),
                        ("X-Mixed", "nope"),
                        ("connection", "close"),
                    ]);
                await conn.WriteHeaderBlockAsync(streamId, headers, false);
                await conn.WriteFrameAsync(Http2FrameType.Data, streamId, 0, "pong"u8.ToArray());
                var trailers = conn.EncodeHeaders([], [("grpc-status", "0")]);
                await conn.WriteHeaderBlockAsync(streamId, trailers, true);
            }
        });

        var proxy = StartQuicProxy(origin.Port, UpstreamHttpProtocol.Http2, ResponseOut("yes"));
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var response = await client.SendAsync("GET", $"localhost:{origin.Port}", "/qpack");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("pong", response.TextBody);
            Assert.AreEqual("\"keep\"", Header(response.ExtraHeaders, "etag"));
            Assert.AreEqual("yes", Header(response.ExtraHeaders, "x-out"));
            Assert.IsNull(Header(response.ExtraHeaders, "x-mixed"));
            Assert.IsNull(Header(response.ExtraHeaders, "connection"));
            Assert.AreEqual("0", Header(response.TrailerHeaders, "grpc-status"));
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task H3ToH2_DirectQpack_PostHeadNoContentAndStreamedBody()
    {
        RequireQuic();
        var post = Encoding.ASCII.GetBytes("ping-body");
        var wide = (64 * 1024) + 1;
        byte[]? seenPost = null;
        string? seenMethod = null;
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, headers, body) = await conn.ReadRequestAsync();
                var path = headers.FirstOrDefault(h => h.Name == ":path").Value;
                var method = headers.FirstOrDefault(h => h.Name == ":method").Value;
                if (path == "/post")
                {
                    seenPost = body;
                    seenMethod = method;
                    var headersBlock = conn.EncodeHeaders(
                        [(":status", "200")],
                        [("content-type", "text/plain"), ("content-length", "4")]);
                    await conn.WriteHeaderBlockAsync(streamId, headersBlock, false);
                    await conn.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "pong"u8.ToArray());
                }
                else if (path == "/head")
                {
                    var headersBlock = conn.EncodeHeaders(
                        [(":status", "200")],
                        [("content-length", "4"), ("content-type", "text/plain")]);
                    await conn.WriteHeaderBlockAsync(streamId, headersBlock, true);
                }
                else if (path == "/empty")
                {
                    var headersBlock = conn.EncodeHeaders([(":status", "204")], []);
                    await conn.WriteHeaderBlockAsync(streamId, headersBlock, true);
                }
                else if (path == "/wide")
                {
                    var headersBlock = conn.EncodeHeaders(
                        [(":status", "200")],
                        [("content-type", "application/octet-stream"), ("content-length", wide.ToString())]);
                    await conn.WriteHeaderBlockAsync(streamId, headersBlock, false);
                    var chunk = new byte[8192];
                    chunk[0] = 0x11;
                    chunk[^1] = 0x22;
                    var left = wide;
                    var offset = 0;
                    while (left > 0)
                    {
                        var n = Math.Min(chunk.Length, left);
                        var last = n == left;
                        await conn.WriteFrameAsync(Http2FrameType.Data, streamId, last ? Http2FrameFlag.EndStream : 0,
                            chunk.AsSpan(0, n).ToArray());
                        offset += n;
                        left -= n;
                    }

                    _ = offset;
                }
            }
        });

        var proxy = StartQuicProxy(origin.Port, UpstreamHttpProtocol.Http2);
        try
        {
            var coalesced = Http2OriginConnection.CoalescedBodySends;
            var exchanges = H3SessionlessDispatch.Exchanges;
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var posted = await client.SendAsync("POST", $"localhost:{origin.Port}", "/post", post);
            Assert.AreEqual(200, posted.StatusCode, posted.TextBody);
            Assert.AreEqual("pong", posted.TextBody);
            Assert.AreEqual("POST", seenMethod);
            CollectionAssert.AreEqual(post, seenPost);
            Assert.IsTrue(H3SessionlessDispatch.Exchanges > exchanges, "POST left the session-less H3 path");
            Assert.IsTrue(Http2OriginConnection.CoalescedBodySends > coalesced,
                "the direct QPACK path did not coalesce the POST body onto the HEADERS write");

            var head = await client.SendAsync("HEAD", $"localhost:{origin.Port}", "/head");
            Assert.AreEqual(200, head.StatusCode, head.TextBody);
            Assert.AreEqual(0, head.Body.Length, "HEAD must not forward an origin body");

            var empty = await client.SendAsync("GET", $"localhost:{origin.Port}", "/empty");
            Assert.AreEqual(204, empty.StatusCode, empty.TextBody);
            Assert.AreEqual(0, empty.Body.Length);

            var streamed = await client.SendAsync("GET", $"localhost:{origin.Port}", "/wide");
            Assert.AreEqual(200, streamed.StatusCode);
            Assert.AreEqual(wide, streamed.Body.Length);
            Assert.AreEqual(0x11, streamed.Body[0]);
            Assert.AreEqual(0x22, streamed.Body[8191], "the first full data frame must survive the stream copy");
            Assert.AreEqual(0x11, streamed.Body[^1], "the one-byte tail frame must be delivered");
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task H3ToH2_LargeBody_StreamsPastTheInlineCap()
    {
        RequireQuic();
        var payload = new byte[70 * 1024];
        payload[0] = 7;
        payload[^1] = 9;
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, _, _) = await conn.ReadRequestAsync();
                var headers = conn.EncodeHeaders(
                    [(":status", "200")],
                    [("content-type", "application/octet-stream"), ("content-length", payload.Length.ToString())]);
                await conn.WriteHeaderBlockAsync(streamId, headers, false);
                var left = payload.Length;
                var offset = 0;
                while (left > 0)
                {
                    var n = Math.Min(8192, left);
                    var last = n == left;
                    await conn.WriteFrameAsync(Http2FrameType.Data, streamId, last ? Http2FrameFlag.EndStream : 0,
                        payload.AsSpan(offset, n).ToArray());
                    offset += n;
                    left -= n;
                }
            }
        });

        var proxy = StartQuicProxy(origin.Port, UpstreamHttpProtocol.Http2);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var response = await client.SendAsync("GET", $"localhost:{origin.Port}", "/big");
            Assert.AreEqual(200, response.StatusCode);
            Assert.AreEqual(payload.Length, response.Body.Length);
            Assert.AreEqual(7, response.Body[0]);
            Assert.AreEqual(9, response.Body[^1]);
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task H3ToH2_ForwardsInterimBeforeTheFinalResponse()
    {
        RequireQuic();
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, _, _) = await conn.ReadRequestAsync();
                var interim = conn.EncodeHeaders([(":status", "103")], [("link", "</app.css>; rel=preload")]);
                await conn.WriteHeaderBlockAsync(streamId, interim, false);
                var headers = conn.EncodeHeaders(
                    [(":status", "200")],
                    [("content-type", "text/plain"), ("content-length", "2")]);
                await conn.WriteHeaderBlockAsync(streamId, headers, false);
                await conn.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "ok"u8.ToArray());
            }
        });

        var proxy = StartQuicProxy(origin.Port, UpstreamHttpProtocol.Http2);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var response = await client.SendAsync("GET", $"localhost:{origin.Port}", "/early");
            Assert.AreEqual(103, response.StatusCode);
            Assert.AreEqual("</app.css>; rel=preload", Header(response.ExtraHeaders, "link"));
            Assert.AreEqual("text/plain", Header(response.TrailerHeaders, "content-type"));
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task SmallPostAndPut_RoundTrip_OnH1H2AndH3()
    {
        RequireQuic();
        var post = Encoding.UTF8.GetBytes("post-body");
        var put = Encoding.UTF8.GetBytes("put-body");

        using var h1 = new TestSuite();
        var h1Server = h1.GetServer();
        byte[]? h1Seen = null;
        h1Server.HandleRequest(async ctx =>
        {
            using var buffer = new System.IO.MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer);
            h1Seen = buffer.ToArray();
            await ctx.Response.WriteAsync("h1");
        });

        byte[]? h2Seen = null;
        using var h2 = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        h2.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, _, body) = await conn.ReadRequestAsync();
                h2Seen = body;
                var headers = conn.EncodeHeaders([(":status", "200")], [("content-length", "2")]);
                await conn.WriteHeaderBlockAsync(streamId, headers, false);
                await conn.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "h2"u8.ToArray());
            }
        });

        byte[]? h3Seen = null;
        await using var h3 = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        h3.HandleRequest(req =>
        {
            h3Seen = req.Body;
            return Task.FromResult(new QuicHttp3Response(200, "h3"));
        });

        var p1 = StartQuicProxy(h1Server.HttpsListeningPort, UpstreamHttpProtocol.Http11);
        var p2 = StartQuicProxy(h2.Port, UpstreamHttpProtocol.Http2);
        var p3 = StartQuicProxy(h3.Port, UpstreamHttpProtocol.Http3);
        try
        {
            await using var c1 = await QuicHttp3Client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, p1.Port), "localhost");
            var r1 = await c1.SendAsync("POST", $"localhost:{h1Server.HttpsListeningPort}", "/echo", post);
            Assert.AreEqual(200, r1.StatusCode, r1.TextBody);
            CollectionAssert.AreEqual(post, h1Seen);

            await using var c2 = await QuicHttp3Client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, p2.Port), "localhost");
            var r2 = await c2.SendAsync("PUT", $"localhost:{h2.Port}", "/echo", put);
            Assert.AreEqual(200, r2.StatusCode, r2.TextBody);
            CollectionAssert.AreEqual(put, h2Seen);

            await using var c3 = await QuicHttp3Client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, p3.Port), "localhost");
            var r3 = await c3.SendAsync("POST", $"localhost:{h3.Port}", "/echo", post);
            Assert.AreEqual(200, r3.StatusCode, r3.TextBody);
            CollectionAssert.AreEqual(post, h3Seen);
        }
        finally
        {
            p1.Dispose();
            p2.Dispose();
            p3.Dispose();
        }
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task H3ToH1_Early64K_StreamsUnknownLengthPost()
    {
        RequireQuic();
        using var suite = new TestSuite();
        var server = suite.GetServer();
        var seen = 0;
        byte first = 0;
        byte last = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HandleRequest(async ctx =>
        {
            try
            {
                if (ctx.Request.Path == "/next")
                {
                    await ctx.Response.WriteAsync("next");
                    return;
                }

                var buf = new byte[8192];
                var got = 0;
                while (got < 8192)
                {
                    var n = await ctx.Request.Body.ReadAsync(buf.AsMemory(0, 8192 - got));
                    if (n == 0)
                        break;
                    if (got == 0)
                        first = buf[0];
                    got += n;
                    last = buf[n - 1];
                }

                ctx.Response.ContentLength = 4;
                await ctx.Response.WriteAsync("pong");
                await ctx.Response.Body.FlushAsync();
                while (true)
                {
                    var n = await ctx.Request.Body.ReadAsync(buf);
                    if (n == 0)
                        break;
                    got += n;
                    last = buf[n - 1];
                }

                seen = got;
            }
            finally
            {
                if (ctx.Request.Path != "/next")
                    done.TrySetResult();
            }
        });

        var proxy = StartQuicProxy(server.HttpsListeningPort, UpstreamHttpProtocol.Http11);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var payload = new byte[65536];
            payload.AsSpan().Fill((byte)'Q');
            payload[0] = (byte)'A';
            payload[^1] = (byte)'Z';
            var before = H3FlatRequestRunner.Completions;
            var response = await client.SendEarlyPostAsync(
                $"localhost:{server.HttpsListeningPort}", "/early", payload, 8192);
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("pong", response.TextBody);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(65536, seen);
            Assert.AreEqual((byte)'A', first);
            Assert.AreEqual((byte)'Z', last);
            Assert.IsTrue(H3FlatRequestRunner.Completions > before);

            var next = await client.SendAsync("GET", $"localhost:{server.HttpsListeningPort}", "/next");
            Assert.AreEqual(200, next.StatusCode, next.TextBody);
            Assert.AreEqual("next", next.TextBody);
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task H3ToH1_EarlyResponseThenClientReset_ForceClosesHalfWrittenOriginAndNextGetRedials()
    {
        RequireQuic();
        using var suite = new TestSuite();
        var server = suite.GetServer();
        string? firstConnection = null;
        string? nextConnection = null;
        var uploadFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HandleRequest(async ctx =>
        {
            if (ctx.Request.Path == "/next")
            {
                nextConnection = ctx.Connection.Id;
                await ctx.Response.WriteAsync("next");
                return;
            }

            firstConnection = ctx.Connection.Id;
            var buf = new byte[8192];
            var got = 0;
            while (got < 8192)
            {
                var n = await ctx.Request.Body.ReadAsync(buf.AsMemory(0, 8192 - got));
                if (n == 0)
                    break;
                got += n;
            }

            ctx.Response.ContentLength = 4;
            await ctx.Response.WriteAsync("pong");
            await ctx.Response.Body.FlushAsync();
            try
            {
                while (await ctx.Request.Body.ReadAsync(buf) > 0)
                {
                }
            }
            catch (Exception)
            {
                // The proxy force-closes the origin because the upload never completed.
            }
            finally
            {
                uploadFinished.TrySetResult();
            }
        });

        var proxy = StartQuicProxy(server.HttpsListeningPort, UpstreamHttpProtocol.Http11);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            await using (var stream = await client.OpenBidirectionalStreamAsync())
            {
                var headers = new List<(string, string)>
                {
                    (":method", "POST"),
                    (":scheme", "https"),
                    (":authority", $"localhost:{server.HttpsListeningPort}"),
                    (":path", "/early-reset"),
                };
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
                var payload = new byte[8192];
                Array.Fill(payload, (byte)'Q');
                await Http3Frame.WriteAsync(stream, Http3FrameType.Data, payload, CancellationToken.None);

                var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
                Assert.IsNotNull(frame, "expected the early response HEADERS frame");
                Assert.AreEqual(Http3FrameType.Headers, frame!.Type);
                var status = 0;
                foreach (var (name, value) in QpackDecoder.Decode(frame.Payload.Span))
                {
                    if (name == ":status" && int.TryParse(value, out var code))
                        status = code;
                }

                Assert.AreEqual(200, status);
                frame.ReturnPayload();
                stream.Abort(QuicAbortDirection.Write, (long)Http3ErrorCode.RequestCancelled);
            }

            await uploadFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var next = await client.SendAsync("GET", $"localhost:{server.HttpsListeningPort}", "/next");
            Assert.AreEqual(200, next.StatusCode, next.TextBody);
            Assert.AreEqual("next", next.TextBody);
            Assert.IsNotNull(firstConnection);
            Assert.IsNotNull(nextConnection);
            Assert.AreNotEqual(firstConnection, nextConnection,
                "the half-written origin connection must be force-closed, never reused");
        }
        finally
        {
            proxy.Dispose();
        }
    }

    /// <summary>
    ///     Bug class: <c>ForwardOverTcpAsync</c> eager-buffers a known-length response up to 64 KiB by
    ///     finishing the upload first, so an origin that answers after the first 8 KiB of a 64 KiB
    ///     upload left the client waiting for response headers it had not yet earned — the exchange
    ///     became half-duplex and the early-response / duplex arms stalled instead of streaming.
    ///     The response must start arriving while the client is still uploading.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task H3ToH1_KnownContentLength64K_OriginAnswersAfter8KiB_StreamsTheResponseDuringUpload()
    {
        RequireQuic();
        using var suite = new TestSuite();
        var server = suite.GetServer();
        var uploadComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = 0;
        server.HandleRequest(async ctx =>
        {
            if (ctx.Request.Path == "/next")
            {
                await ctx.Response.WriteAsync("next");
                return;
            }

            var buf = new byte[8192];
            var got = 0;
            while (got < 8192)
            {
                var n = await ctx.Request.Body.ReadAsync(buf.AsMemory(0, 8192 - got), ctx.RequestAborted);
                if (n == 0)
                    break;
                got += n;
            }

            // Answer while the client still owes ~56 KiB: a bridge that drains the request first
            // never reaches this write until the client has given up waiting.
            ctx.Response.ContentLength = 4;
            await ctx.Response.WriteAsync("pong");
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

            try
            {
                while (true)
                {
                    var n = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted);
                    if (n == 0)
                        break;
                    got += n;
                }

                seen = got;
            }
            finally
            {
                uploadComplete.TrySetResult();
            }
        });

        var proxy = StartQuicProxy(server.HttpsListeningPort, UpstreamHttpProtocol.Http11);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var payload = new byte[65536];
            payload.AsSpan().Fill((byte)'Q');
            payload[0] = (byte)'A';
            payload[^1] = (byte)'Z';

            // The helper only sends the remaining 56 KiB after the origin's response headers
            // arrive, so a half-duplex bridge deadlocks here instead of streaming.
            var before = H3FlatRequestRunner.Completions;
            var handoffs = H3FlatRequestRunner.Handoffs;
            QuicHttp3Response response;
            using (var early = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                try
                {
                    response = await client.SendContentLengthEarlyPostAsync(
                        $"localhost:{server.HttpsListeningPort}", "/early-known", payload, 8192,
                        early.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException
                    or System.Net.Quic.QuicException)
                {
                    Assert.Fail("The origin response did not arrive while the client was still "
                                + $"uploading: {ex.GetType().Name}");
                    return;
                }
            }

            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("pong", response.TextBody);
            await uploadComplete.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(65536, seen, "the whole upload must still reach the origin");
            Assert.IsTrue(H3FlatRequestRunner.Completions > before,
                "the known-length POST must stay on the flat path");
            Assert.AreEqual(handoffs, H3FlatRequestRunner.Handoffs,
                "the known-length POST must not hand off");

            var next = await client.SendAsync("GET", $"localhost:{server.HttpsListeningPort}", "/next");
            Assert.AreEqual(200, next.StatusCode, next.TextBody);
            Assert.AreEqual("next", next.TextBody);
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ContentLengthBoundary_16384StaysSessionless_16385UsesTheSessionPath()
    {
        RequireQuic();
        using var suite = new TestSuite();
        var server = suite.GetServer();
        server.HandleRequest(async ctx =>
        {
            using var buffer = new System.IO.MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer);
            await ctx.Response.WriteAsync(buffer.Length.ToString());
        });

        // A non-null access-log sink disables the flat runner so this test keeps exercising the
        // small-body sessionless path in Http3RequestStream.HandleAsync.
        var proxy = StartQuicProxy(server.HttpsListeningPort, UpstreamHttpProtocol.Http11, sink: new ListSink());
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var before = H3SessionlessDispatch.SmallBodies;
            var fit = new byte[16384];
            var inside = await client.SendAsync("POST", $"localhost:{server.HttpsListeningPort}", "/edge", fit);
            Assert.AreEqual(200, inside.StatusCode, inside.TextBody);
            Assert.AreEqual("16384", inside.TextBody);
            Assert.AreEqual(before + 1, H3SessionlessDispatch.SmallBodies);

            var over = new byte[16385];
            var outside = await client.SendAsync("POST", $"localhost:{server.HttpsListeningPort}", "/edge", over);
            Assert.AreEqual(200, outside.StatusCode, outside.TextBody);
            Assert.AreEqual("16385", outside.TextBody);
            Assert.AreEqual(before + 1, H3SessionlessDispatch.SmallBodies);
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task NonIdempotentPost_IsNotReplayed_WhenTheOriginGoesAway()
    {
        RequireQuic();
        var hits = 0;
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            Interlocked.Increment(ref hits);
            await conn.SendInitialSettingsAsync();
            var (streamId, _, body) = await conn.ReadRequestAsync();
            Assert.AreEqual(4, body.Length);
            var goAway = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(goAway.AsSpan(0, 4), 0);
            BinaryPrimitives.WriteUInt32BigEndian(goAway.AsSpan(4, 4), (uint)Http2ErrorCode.NoError);
            await conn.WriteFrameAsync(Http2FrameType.GoAway, 0, 0, goAway);
            _ = streamId;
        });

        var proxy = StartQuicProxy(origin.Port, UpstreamHttpProtocol.Http2);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            try
            {
                await client.SendAsync("POST", $"localhost:{origin.Port}", "/once", "ping"u8.ToArray());
            }
            catch (Exception)
            {
                // The origin closed the stream after accepting the body.
            }

            await Task.Delay(400);
            Assert.AreEqual(1, hits);
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task MultiBackend_StaticTransforms_ForwardedHeaders_AndAccessLog()
    {
        RequireQuic();
        await using var left = StartCleartext();
        await using var right = StartCleartext();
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

        var proxy = StartQuicProxy(left.Port, UpstreamHttpProtocol.Http2, ResponseOut("yes"), manager, sink, cleartext: true);
        try
        {
            await using var client = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.Port), "localhost");
            var one = await client.SendAsync("GET", "app.test", "/lb");
            var two = await client.SendAsync("GET", "app.test", "/lb");
            Assert.AreEqual(200, one.StatusCode, one.TextBody);
            Assert.AreEqual(200, two.StatusCode, two.TextBody);
            Assert.AreEqual("yes", Header(one.ExtraHeaders, "x-out"));
            Assert.AreEqual(1, left.Hits);
            Assert.AreEqual(1, right.Hits);
            Assert.IsTrue(left.SawMark || right.SawMark);
            Assert.IsTrue(left.SawForwarded || right.SawForwarded);
            var logDeadline = DateTime.UtcNow.AddSeconds(2);
            while (sink.Records.Count < 2 && DateTime.UtcNow < logDeadline)
                await Task.Delay(20);
            Assert.IsTrue(sink.Records.Count >= 2, $"access records={sink.Records.Count}");
            Assert.IsTrue(sink.Records.All(r => r.Protocol == "h3"));
            Assert.IsTrue(sink.Records.Any(r => r.DestinationId == "a"));
            Assert.IsTrue(sink.Records.Any(r => r.DestinationId == "b"));
            Assert.AreEqual("all", sink.Records[0].RouteId);
        }
        finally
        {
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task FlatConnect_ReachesH1AndH3_AndDoesNotReplayADroppedPost()
    {
        RequireQuic();
        using var suite = new TestSuite();
        var server = suite.GetServer();
        server.HandleRequest(async ctx => await ctx.Response.WriteAsync("h1"));
        var h1 = StartQuicProxy(server.HttpsListeningPort, UpstreamHttpProtocol.Http11, ResponseOut("yes"));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var dropPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var postHits = 0;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            while (Volatile.Read(ref postHits) < 1)
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                using var net = tcp.GetStream();
                var buf = new byte[8192];
                var read = 0;
                var text = string.Empty;
                while (read < buf.Length)
                {
                    var n = await net.ReadAsync(buf.AsMemory(read));
                    if (n == 0)
                        break;
                    read += n;
                    text = Encoding.ASCII.GetString(buf, 0, read);
                    if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                        break;
                }

                if (text.StartsWith("POST ", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref postHits);
                    accepted.TrySetResult();
                }
                else
                    getAccepted.TrySetResult();
            }
        });
        var drop = StartQuicProxy(dropPort, UpstreamHttpProtocol.Http11, ResponseOut("yes"), cleartext: true);

        await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleRequest(_ => Task.FromResult(new QuicHttp3Response(200, "h3")));
        var h3 = StartQuicProxy(origin.Port, UpstreamHttpProtocol.Http3, ResponseOut("yes"));
        try
        {
            await using var c1 = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, h1.Port), "localhost");
            var ok = await c1.SendAsync("GET", $"localhost:{server.HttpsListeningPort}", "/flat");
            Assert.AreEqual(200, ok.StatusCode, ok.TextBody);
            Assert.AreEqual("yes", Header(ok.ExtraHeaders, "x-out"));
            var empty = await c1.SendAsync(
                "POST", $"localhost:{server.HttpsListeningPort}", "/empty",
                extraRequestHeaders: [("content-length", "0")]);
            Assert.AreEqual(200, empty.StatusCode, empty.TextBody);

            await using var c2 = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, drop.Port), "localhost");
            try
            {
                await c2.SendAsync("GET", $"127.0.0.1:{dropPort}", "/drop");
            }
            catch (Exception)
            {
                // The origin closed before a status line. Idempotent GET may retry once.
            }

            await getAccepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Exception? dropped = null;
            try
            {
                await c2.SendAsync("POST", $"127.0.0.1:{dropPort}", "/drop", "gone"u8.ToArray());
            }
            catch (Exception ex)
            {
                dropped = ex;
            }

            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(1, Volatile.Read(ref postHits), dropped?.ToString());

            await using var c3 = await QuicHttp3Client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, h3.Port), "localhost");
            var viaQuic = await c3.SendAsync("GET", $"localhost:{origin.Port}", "/flat");
            Assert.AreEqual(200, viaQuic.StatusCode, viaQuic.TextBody);
            Assert.AreEqual("yes", Header(viaQuic.ExtraHeaders, "x-out"));
        }
        finally
        {
            h1.Dispose();
            drop.Dispose();
            h3.Dispose();
            listener.Stop();
        }
    }

    private static List<TransformConfig> ResponseOut(string value) =>
    [
        new TransformConfig
        {
            Kind = TransformKinds.ResponseHeaderSet,
            Parameters = new Dictionary<string, string> { ["name"] = "X-Out", ["value"] = value },
        },
    ];

    private static Running StartQuicProxy(
        int originPort,
        UpstreamHttpProtocol upstream,
        List<TransformConfig>? transforms = null,
        ClusterManager? manager = null,
        ListSink? sink = null,
        bool cleartext = false)
    {
        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = cleartext ? "127.0.0.1" : "localhost",
            ForwardPort = originPort,
            ForwardCleartext = cleartext,
        };
        quicEp.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = upstream;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttp2 = true,
            EnableHttpsSvcbDnsDiscovery = false,
        };
        if (sink != null)
            proxy.LiteAccessLogSink = sink;
        if (manager != null)
        {
            proxy.ForwardedHeaders = new ForwardedHeadersConfig { XForwardedFor = ForwardedHeaderAction.Append };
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
        else if (transforms != null)
        {
            // A single flat route so the response transform runs without a session.
            var one = new ClusterManager();
            one.ApplyAsync(
            [
                new ClusterConfig
                {
                    Id = "c",
                    Algorithm = LoadBalanceAlgorithm.RoundRobin,
                    Destinations = [new DestinationConfig { Id = "a", Address = "localhost", Port = originPort }],
                },
            ]).AsTask().GetAwaiter().GetResult();
            proxy.ReverseProxy = new ReverseProxyOptions
            {
                Routes =
                [
                    new RouteConfig
                    {
                        Id = "all",
                        ClusterId = "c",
                        Match = new RouteMatch { Path = "/", PathKind = PathMatchKind.Prefix },
                        Transforms = transforms,
                    },
                ],
                ClusterManager = one,
                RouteMatcher = new RouteMatcher(),
                LoadBalancer = new LoadBalancer(),
                TransformEngine = new TransformEngine(),
            };
        }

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
        return new Running(proxy, quicEp.Port);
    }

    private static ClearOrigin StartCleartext()
    {
        var origin = new ClearOrigin();
        var server = Http2RawOriginServer.CreateCleartext();
        origin.Server = server;
        var hitRef = origin;
        server.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, headers, _) = await conn.ReadRequestAsync();
                Interlocked.Increment(ref hitRef.Hits);
                if (headers.Any(h => h.Name.Equals("x-mark", StringComparison.OrdinalIgnoreCase) && h.Value == "flat"))
                    hitRef.SawMark = true;
                if (headers.Any(h => h.Name.Equals("x-forwarded-for", StringComparison.OrdinalIgnoreCase)))
                    hitRef.SawForwarded = true;
                var block = conn.EncodeHeaders([(":status", "200")], [("content-length", "2")]);
                await conn.WriteHeaderBlockAsync(streamId, block, false);
                await conn.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, "ok"u8.ToArray());
            }
        });
        return origin;
    }

    private static string? Header(IReadOnlyList<(string Name, string Value)>? headers, string name) =>
        headers?.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private sealed class ListSink : ILiteAccessLogSink
    {
        public List<LiteAccessLogRecord> Records { get; } = new();

        public void Record(in LiteAccessLogRecord record)
        {
            lock (Records)
                Records.Add(record);
        }
    }

    private sealed class Running : IDisposable
    {
        private readonly ProxyServer proxy;
        public int Port { get; }

        public Running(ProxyServer proxy, int port)
        {
            this.proxy = proxy;
            Port = port;
        }

        public void Dispose()
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    private sealed class ClearOrigin : IAsyncDisposable
    {
        public Http2RawOriginServer Server = null!;
        public int Port => Server.Port;
        public int Hits;
        public bool SawMark;
        public bool SawForwarded;

        public ValueTask DisposeAsync()
        {
            Server.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
#pragma warning restore TWP001
#pragma warning restore CA1416
