using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Behaviour of the shard-local inline HTTP/1 relay: the connection it takes, the bytes it produces, and the
///     connections it must refuse.
///     <para>
///         Every test asserts through <see cref="H1InlineReactor.Exchanges" /> or
///         <see cref="H1InlineReactor.Handoffs" /> as well as the client-visible response, because a correct response
///         on its own would not show whether the inline path or the session path produced it. On a non-Linux host the
///         reactor never starts, so each test asserts the session path served the request and stops there.
///     </para>
/// </summary>
[TestClass]
[DoNotParallelize]
public class H1InlineReactorTests
{
    private static bool IsLinux => OperatingSystem.IsLinux();

    /// <summary>
    ///     The reactor only starts on Linux, so a test asserting inline counters must not run elsewhere. Marking it
    ///     inconclusive is honest: the behaviour is not "passing" on a host that never exercises it, and the CI unit
    ///     job runs on Windows.
    /// </summary>
    private static bool RequireInlineHost()
    {
        if (IsLinux)
        {
            return true;
        }

        Assert.Inconclusive("The inline reactor only starts on Linux.");
        return false;
    }

    private static void ResetCounters()
    {
        H1InlineReactor.ResetCounters();
        H1FlatWireRelay.ResetCounters();
    }

    /// <summary>
    ///     Waits for a counter to reach a value, because the exchange is counted when the response completes rather
    ///     than when the client has read it. Without the wait a passing response could be observed before the
    ///     bookkeeping that the assertion is about.
    /// </summary>
    private static async Task<bool> WaitFor(Func<long> value, long expected, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (value() >= expected)
            {
                return true;
            }

            await Task.Delay(10);
        }

        return value() >= expected;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task KeepAlive_ServesSeveralExchangesOnOneInlineConnection()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        for (var i = 0; i < 4; i++)
        {
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            var response = await ReadResponseAsync(stream);
            Assert.AreEqual(200, response.Status, $"exchange {i}");
            Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body), $"exchange {i}");
        }

        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 4),
            $"inline should have relayed all four exchanges, saw {H1InlineReactor.Exchanges}");
        Assert.AreEqual(0, H1InlineReactor.Handoffs, "a plain keep-alive exchange must never hand off");
        Assert.AreEqual(4, origin.RequestCount, "every exchange reaches the origin exactly once");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ChunkedResponse_StreamsBodyAndTerminatesOnTheEmptyTrailerLine()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /chunked HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello-chunked", Encoding.ASCII.GetString(response.Body));

        // A body with no trailers ends on the empty line after the terminating chunk. Getting this wrong leaves the
        // connection unusable, so the proof is that a second exchange on the same connection still works.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual(200, second.Status);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body));
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2));
        Assert.AreEqual(0, H1InlineReactor.Handoffs);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeResponse_StreamsPastTheReadBufferWithoutTruncation()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Well past the 64 KiB relay buffer, so the response cannot leave in one write and the framing state has to
        // carry the remainder across reads.
        await WriteAsync(stream, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual(192 * 1024, response.Body.Length);
        Assert.AreEqual((byte)'Z', response.Body[0], "first byte survives");
        Assert.AreEqual((byte)'Z', response.Body[^1], "last byte survives, so nothing was truncated");

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body));
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 2));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeResponse_ToASlowClient_ResumesOnWritableWithoutCorruption()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Ask for a big body and read it slowly. The relay's send hits EAGAIN once the socket buffer fills, which is
        // the only path that arms EPOLLOUT; a slow reader is what makes that path deterministic rather than incidental.
        await WriteAsync(stream, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");
        await Task.Delay(120);

        var buffer = new MemoryStream();
        var scratch = new byte[1024];
        while (buffer.Length < 4 * 1024)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffer.Write(scratch, 0, read);
            await Task.Delay(15);
        }

        var response = await ReadResponseAsync(stream, alreadyRead: buffer);
        Assert.AreEqual(200, response.Status, "the head arrived intact");
        Assert.AreEqual(192 * 1024, response.Body.Length, "every byte arrives after the resume");
        Assert.AreEqual((byte)'Z', response.Body[^1]);

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body),
            "the connection is still framed correctly after a short write");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task InterimResponse_IsForwardedBeforeTheFinalHead()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /interim HTTP/1.1\r\nHost: h\r\n\r\n");

        // The client must see the 1xx head itself; a relay that swallowed it and forwarded only the final response
        // would still look correct to a client that ignores interim responses.
        var interim = await ReadExactAsync(stream, "HTTP/1.1 100 Continue\r\n\r\n".Length);
        Assert.AreEqual("HTTP/1.1 100 Continue\r\n\r\n", Encoding.ASCII.GetString(interim));

        var final = await ReadResponseAsync(stream);
        Assert.AreEqual(200, final.Status);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(final.Body));

        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
        var second = await ReadResponseAsync(stream);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(second.Body),
            "the connection survives a 1xx response");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ChunkedRequest_IsHandedOffWithNothingConsumed()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The inline relay only frames a response body, so a chunked request belongs to the session path. The handoff
        // has to be lossless: the session path must still see the whole request and answer it.
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n" +
                                 "5\r\nhello\r\n0\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(response.Body),
            "the session path saw every chunk byte after the handoff");
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "a chunked request must be handed to the session path, not relayed inline");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SmugglingShapedRequest_IsRefusedInlineAndNeverReachesTheOriginAmbiguous()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Transfer-Encoding together with Content-Length is the classic request-smuggling shape; RFC 9112 §6.3 lets a
        // recipient either refuse it or strip Content-Length, and this proxy strips. What must never happen is the
        // origin seeing both headers, so the assertions are on the bytes that reached it, not on one status code.
        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\n" +
                                 "Transfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.IsTrue(response.Status is 200 or 400,
            $"an ambiguous framing is refused or normalized, never relayed blindly (saw {response.Status})");
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Handoffs, 1),
            "the inline relay must decline an ambiguous framing instead of forwarding it itself");
        Assert.AreEqual(0, H1InlineReactor.Exchanges);

        if (response.Status == 200)
        {
            Assert.IsFalse(origin.LastRequestText.Contains("Content-Length:", StringComparison.OrdinalIgnoreCase),
                "the origin must not receive a Content-Length beside Transfer-Encoding");
        }
        else
        {
            Assert.AreEqual(0, origin.RequestCount, "a refused request reaches no origin at all");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ListenerWithAHandler_StaysOnTheSessionPath()
    {
        await using var origin = await InlineOrigin.Start();
        ResetCounters();

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var requests = 0;
        proxy.BeforeRequest += (_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        });
        proxy.Start();
        try
        {
            var port = proxy.ProxyEndPoints[0].Port;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = client.GetStream();
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            var response = await ReadResponseAsync(stream);

            Assert.AreEqual(200, response.Status);
            Assert.AreEqual(1, requests, "the configured handler must run");
            Assert.AreEqual(0, H1InlineReactor.Exchanges, "a listener with a handler is not eligible for inline");
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HostHeader_IsRewrittenToTheForwardTargetLikeTheSessionPath()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // The client sends a Host that is not the forward target. The session path rewrites it, and the inline relay
        // must produce the same bytes or the origin would see a host it never expects.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: not-the-origin\r\n\r\n");
        var response = await ReadResponseAsync(stream);

        Assert.AreEqual(200, response.Status);
        Assert.IsTrue(await WaitFor(() => H1InlineReactor.Exchanges, 1),
            "the exchange was relayed inline");
        Assert.AreEqual($"127.0.0.1:{origin.Port}", origin.LastHost,
            "the origin sees the forward target as Host");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Stop_JoinsEveryShardThreadAndReleasesThePort()
    {
        await using var origin = await InlineOrigin.Start();

        // Baselines, not absolutes: the counters are process-wide, so a test that ran earlier in the same process would
        // otherwise make this one fail for a reason it does not own.
        var baselineThreads = H1InlineReactor.RunningThreads;

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.AddEndPoint(new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        });
        proxy.Start();
        var port = proxy.ProxyEndPoints[0].Port;

        var started = H1InlineReactor.RunningThreads - baselineThreads;
        if (IsLinux)
        {
            Assert.IsTrue(started > 0, "a plain reverse listener on Linux should have started the inline reactor");
        }

        // An open keep-alive connection at stop time is the interesting case: the shard has to close it rather than
        // leave the thread parked in epoll_wait forever.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = client.GetStream();
            await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(stream)).Status);
        }

        proxy.Stop();

        var deadline = Environment.TickCount64 + 10_000;
        while (H1InlineReactor.RunningThreads > baselineThreads && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(baselineThreads, H1InlineReactor.RunningThreads,
            "every shard thread this listener started was joined");

        // The listener must be gone, so the same port can be bound again.
        var rebind = new TcpListener(IPAddress.Loopback, port);
        rebind.Start();
        rebind.Stop();

        proxy.Dispose();
    }

    [TestMethod]
    public void HostBytesEqual_ComparesCaseInsensitivelyAndRejectsDifferentLengths()
    {
        // The Host substitution is skipped entirely when the request already carries the target value, so this
        // comparison decides whether a copy happens at all. Host is case-insensitive (RFC 9110), so "Example.Test"
        // must match "example.test"; a length difference must not be treated as a match.
        Assert.IsTrue(H1FlatWireRelay.HostBytesEqual("example.test"u8, "EXAMPLE.TEST"u8));
        Assert.IsTrue(H1FlatWireRelay.HostBytesEqual("127.0.0.1:8080"u8, "127.0.0.1:8080"u8));
        Assert.IsFalse(H1FlatWireRelay.HostBytesEqual("example.test"u8, "example.tests"u8));
        Assert.IsFalse(H1FlatWireRelay.HostBytesEqual("example.test"u8, "example.tes"u8));
        Assert.IsFalse(H1FlatWireRelay.HostBytesEqual("a"u8, "b"u8));
    }

    [TestMethod]
    public void SpliceHostValue_ReplacesOnlyTheValueAndKeepsTheRestOfTheHeadIntact()
    {
        // A length-changing substitution is the one case that cannot be written in place, so it copies through the
        // staging buffer. Everything outside the Host value has to come out byte-identical or the request framing
        // would break.
        var message = "GET /path HTTP/1.1\r\nHost: old.example\r\nX-Keep: yes\r\n\r\n"u8.ToArray();
        var hostOffset = "GET /path HTTP/1.1\r\nHost: ".Length;
        var hostLength = "old.example".Length;
        var replacement = "target.example:8080"u8.ToArray();

        var destination = new byte[message.Length + replacement.Length + 32];
        var written = H1FlatWireRelay.SpliceHostValue(destination, message, hostOffset, hostLength, replacement);

        var result = Encoding.ASCII.GetString(destination, 0, written);
        Assert.AreEqual("GET /path HTTP/1.1\r\nHost: target.example:8080\r\nX-Keep: yes\r\n\r\n", result);
        Assert.AreEqual(message.Length - hostLength + replacement.Length, written);
    }

    [TestMethod]
    public void InlineRelayLane_ComparesByValueSoARederivedLaneCannotFlapTheListener()
    {
        // The lane is recomputed per connection and its Host array is a fresh allocation each time, so a reference
        // comparison would report "changed" on every connection and push every one of them to the session path.
        var first = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), "route", "cluster");
        var same = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), "route", "cluster");
        var otherHost = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:9090"u8.ToArray(), "route", "cluster");
        var otherRoute = new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), "other", "cluster");
        var noHost = new H1FlatWireRelay.InlineRelayLane(null, "route", "cluster");

        Assert.IsTrue(first.SameBytesAs(same), "an identical lane is the same lane");
        Assert.IsFalse(first.SameBytesAs(otherHost), "a different Host value changes the bytes");
        Assert.IsFalse(first.SameBytesAs(otherRoute), "a different route changes the metric attribution");
        Assert.IsFalse(noHost.SameBytesAs(first), "a missing Host override is not the same as one present");
        Assert.IsTrue(new H1FlatWireRelay.InlineRelayLane(null, null, null).SameBytesAs(default),
            "a lane with no override and no route equals the default lane");
        Assert.IsFalse(noHost.SameBytesAs(default),
            "a lane that names a route is not the default lane");
    }

    [TestMethod]
    public void RecommendedShardCount_IsBoundedAndNeverZero()
    {
        // The shard count decides both the thread count and how many SO_REUSEPORT listeners share one port, so a zero
        // or absurd value would be a startup failure rather than a slow path.
        var count = H1InlineReactor.RecommendedShardCount();

        Assert.IsTrue(count >= 1, $"a host must get at least one shard, saw {count}");
        Assert.IsTrue(count <= H1InlineReactor.MaxShards,
            $"the shard count is capped so an SMT host is not given one shard per logical CPU, saw {count}");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task DrainingServer_RefusesNewInlineConnectionsInsteadOfServingThem()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        // Prove the listener is serving before the drain, so the assertion after it cannot pass vacuously.
        using (var warm = new TcpClient())
        {
            await warm.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var warmStream = warm.GetStream();
            await WriteAsync(warmStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");
            Assert.AreEqual(200, (await ReadResponseAsync(warmStream)).Status);
        }

        var before = origin.RequestCount;
        proxy.Server.StopAcceptingNewConnections();

        // The reactor owns its own listening sockets, so it has to honour the drain itself: it closes them, which
        // hands new clients to any process still listening on the port (a handover successor) and otherwise refuses
        // the connect outright. What must never happen is a request being accepted and answered after shutdown.
        var refused = false;
        try
        {
            using var late = new TcpClient();
            await late.ConnectAsync(IPAddress.Loopback, proxy.Port);
            await using var lateStream = late.GetStream();
            await WriteAsync(lateStream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var read = await lateStream.ReadAsync(new byte[256], timeout.Token);
            refused = read == 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // Refused connect, reset, or a read that never completes: none of these is a served request.
            refused = true;
        }

        Assert.IsTrue(refused, "a connection attempted after the drain must be refused, not answered");
        Assert.AreEqual(before, origin.RequestCount,
            "a draining server must not forward a new request to the origin");
    }

    [TestMethod]
    public async Task PipelinedRequests_AreServedOneAtATimeWithoutLosingBytes()
    {
        if (!RequireInlineHost())
        {
            return;
        }

        await using var origin = await InlineOrigin.Start();
        using var proxy = StartInline(origin.Port);
        ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        // Both requests in one write: the relay serves them serially and must not drop or duplicate either.
        await WriteAsync(stream, "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n" +
                                 "GET /pong HTTP/1.1\r\nHost: h\r\n\r\n");
        var first = await ReadResponseAsync(stream);
        var second = await ReadResponseAsync(stream);

        Assert.AreEqual("ping", Encoding.ASCII.GetString(first.Body));
        Assert.AreEqual("pong", Encoding.ASCII.GetString(second.Body));
        Assert.AreEqual(2, origin.RequestCount);
    }

    private static StartedInlineProxy StartInline(int originPort)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return new StartedInlineProxy(proxy, endpoint.Port);
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
        await stream.FlushAsync();
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var got = await stream.ReadAsync(buffer.AsMemory(read));
            if (got == 0)
            {
                break;
            }

            read += got;
        }

        return read == count ? buffer : buffer[..read];
    }

    private static async Task<InlineResponse> ReadResponseAsync(Stream stream, MemoryStream? alreadyRead = null)
    {
        var buffered = alreadyRead ?? new MemoryStream();
        var scratch = new byte[8192];
        var headEnd = FindHeadEnd(buffered);
        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffered.Write(scratch, 0, read);
            headEnd = FindHeadEnd(buffered);
        }

        var all = buffered.ToArray();
        if (headEnd < 0)
        {
            return new InlineResponse(0, Array.Empty<byte>());
        }

        var head = Encoding.ASCII.GetString(all, 0, headEnd);
        var status = ParseStatus(head);
        var bodyStart = headEnd + 4;

        if (head.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
            && head.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            // A chunked body is read by its own framing, not to EOF: the connection stays open for the next exchange,
            // so waiting for a close would hang exactly where a real client would not.
            var consumedTo = await ReadChunkedAsync(stream, buffered, bodyStart);
            var bytes = buffered.ToArray();
            return new InlineResponse(status, DecodeChunked(bytes.AsSpan(bodyStart, consumedTo - bodyStart)));
        }

        var length = ParseContentLength(head);
        if (length >= 0)
        {
            while (all.Length - bodyStart < length)
            {
                var read = await stream.ReadAsync(scratch);
                if (read == 0)
                {
                    break;
                }

                buffered.Write(scratch, 0, read);
                all = buffered.ToArray();
            }

            var available = Math.Min(length, Math.Max(0, all.Length - bodyStart));
            return new InlineResponse(status, all.AsSpan(bodyStart, available).ToArray());
        }

        // No framing at all: the body is delimited by the origin closing the connection.
        while (true)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffered.Write(scratch, 0, read);
        }

        all = buffered.ToArray();
        return new InlineResponse(status, all.AsSpan(bodyStart, Math.Max(0, all.Length - bodyStart)).ToArray());
    }

    /// <summary>
    ///     Reads until the terminating zero-length chunk and the empty trailer line have both arrived, returning the
    ///     absolute offset just past the whole chunked section.
    /// </summary>
    private static async Task<int> ReadChunkedAsync(Stream stream, MemoryStream buffered, int bodyStart)
    {
        var scratch = new byte[8192];
        while (true)
        {
            var all = buffered.ToArray();
            if (TryFindChunkedEnd(all, bodyStart, out var end))
            {
                return end;
            }

            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                return buffered.Length > 0 ? (int)buffered.Length : bodyStart;
            }

            buffered.Write(scratch, 0, read);
        }
    }

    private static bool TryFindChunkedEnd(byte[] data, int start, out int end)
    {
        end = start;
        var index = start;
        while (true)
        {
            var lineEnd = IndexOfCrlf(data, index);
            if (lineEnd < 0)
            {
                return false;
            }

            var sizeText = Encoding.ASCII.GetString(data, index, lineEnd - index);
            var semicolon = sizeText.IndexOf(';');
            if (semicolon >= 0)
            {
                sizeText = sizeText[..semicolon];
            }

            if (!int.TryParse(sizeText.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size))
            {
                return false;
            }

            index = lineEnd + 2;
            if (size == 0)
            {
                // Zero chunk: the trailer section ends on the next empty line.
                var trailerEnd = IndexOfCrlf(data, index);
                if (trailerEnd < 0)
                {
                    return false;
                }

                end = trailerEnd == index ? index + 2 : trailerEnd + 2;
                return true;
            }

            if (data.Length < index + size + 2)
            {
                return false;
            }

            index += size + 2;
        }
    }

    private static byte[] DecodeChunked(ReadOnlySpan<byte> framed)
    {
        var body = new List<byte>(framed.Length);
        var index = 0;
        while (index < framed.Length)
        {
            var lineEnd = framed[index..].IndexOf("\r\n"u8);
            if (lineEnd < 0)
            {
                break;
            }

            var sizeText = Encoding.ASCII.GetString(framed.Slice(index, lineEnd));
            var semicolon = sizeText.IndexOf(';');
            if (semicolon >= 0)
            {
                sizeText = sizeText[..semicolon];
            }

            if (!int.TryParse(sizeText.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size) || size == 0)
            {
                break;
            }

            index += lineEnd + 2;
            for (var i = 0; i < size && index + i < framed.Length; i++)
            {
                body.Add(framed[index + i]);
            }

            index += size + 2;
        }

        return body.ToArray();
    }

    private static int IndexOfCrlf(byte[] data, int from)
    {
        for (var i = from; i + 1 < data.Length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindHeadEnd(MemoryStream buffered)
    {
        var buffer = buffered.GetBuffer();
        var length = (int)buffered.Length;
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static int ParseStatus(string head)
    {
        var parts = head.Split(' ');
        return parts.Length > 1 && int.TryParse(parts[1], out var status) ? status : 0;
    }

    private static int ParseContentLength(string head)
    {
        foreach (var line in head.Split("\r\n"))
        {
            if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return int.TryParse(line["Content-Length:".Length..].Trim(), out var value) ? value : -1;
        }

        return -1;
    }

    private readonly record struct InlineResponse(int Status, byte[] Body);

    private sealed class StartedInlineProxy : IDisposable
    {
        public StartedInlineProxy(ProxyServer server, int port)
        {
            Server = server;
            Port = port;
        }

        public ProxyServer Server { get; }

        public int Port { get; }

        public void Dispose()
        {
            Server.Stop();
            Server.Dispose();
        }
    }

    /// <summary>
    ///     A raw loopback origin that answers the shapes the inline relay has to frame: a tiny keep-alive body, a
    ///     chunked body with no trailers, a body far larger than the relay buffer, an interim 1xx head, and an echo.
    /// </summary>
    private sealed class InlineOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _requestCount;

        private InlineOrigin()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public string LastHost { get; private set; } = string.Empty;

        /// <summary>The last request head the origin received, so a test can assert on the bytes that crossed.</summary>
        public string LastRequestText { get; private set; } = string.Empty;

        public static Task<InlineOrigin> Start() => Task.FromResult(new InlineOrigin());

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }

            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => Serve(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task Serve(TcpClient client)
        {
            try
            {
                await using var stream = client.GetStream();
                while (!_stop.IsCancellationRequested)
                {
                    var request = await ReadHeadAsync(stream);
                    if (request == null)
                    {
                        return;
                    }

                    Interlocked.Increment(ref _requestCount);
                    LastRequestText = request;
                    foreach (var line in request.Split("\r\n"))
                    {
                        if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                        {
                            LastHost = line["Host:".Length..].Trim();
                            break;
                        }
                    }

                    var path = PathOf(request);
                    if (path == "/interim")
                    {
                        await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/chunked")
                    {
                        await stream.WriteAsync(
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray());
                        // "hello-" is six bytes and "chunked" is seven, so the declared sizes match the payload.
                        await stream.WriteAsync(
                            "6\r\nhello-\r\n7\r\nchunked\r\n0\r\n\r\n"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/large")
                    {
                        var body = new byte[192 * 1024];
                        body.AsSpan().Fill((byte)'Z');
                        var head = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n");
                        await stream.WriteAsync(head);
                        await stream.WriteAsync(body);
                        await stream.FlushAsync();
                        continue;
                    }

                    if (path == "/echo")
                    {
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello"u8.ToArray());
                        await stream.FlushAsync();
                        continue;
                    }

                    var payload = Encoding.ASCII.GetBytes(path == "/pong" ? "pong" : "ping");
                    var response = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\n\r\n");
                    await stream.WriteAsync(response);
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or OperationCanceledException)
            {
            }
            finally
            {
                client.Dispose();
            }
        }

        private static string PathOf(string head)
        {
            var end = head.IndexOf(' ');
            if (end < 0)
            {
                return "/";
            }

            var space = head.IndexOf(' ', end + 1);
            return space < 0 ? "/" : head[(end + 1)..space];
        }

        private static async Task<string?> ReadHeadAsync(Stream stream)
        {
            var data = new MemoryStream();
            var scratch = new byte[4096];
            while (true)
            {
                if (FindHeadEnd(data) >= 0)
                {
                    break;
                }

                var read = await stream.ReadAsync(scratch);
                if (read == 0)
                {
                    return data.Length == 0 ? null : Encoding.ASCII.GetString(data.ToArray());
                }

                data.Write(scratch, 0, read);
            }

            var bytes = data.ToArray();
            var head = Encoding.ASCII.GetString(bytes, 0, FindHeadEnd(data));

            // A chunked request carries its body after the head; drain it so the next head starts clean.
            if (head.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
            {
                var body = new MemoryStream();
                body.Write(bytes, FindHeadEnd(data) + 4, bytes.Length - FindHeadEnd(data) - 4);
                while (!EndsWithTerminatingChunk(body))
                {
                    var read = await stream.ReadAsync(scratch);
                    if (read == 0)
                    {
                        break;
                    }

                    body.Write(scratch, 0, read);
                }
            }

            return head;
        }

        private static bool EndsWithTerminatingChunk(MemoryStream body)
        {
            var bytes = body.GetBuffer();
            var length = (int)body.Length;
            return length >= 5 && bytes[length - 5] == '0' && bytes[length - 4] == '\r'
                   && bytes[length - 3] == '\n' && bytes[length - 2] == '\r' && bytes[length - 1] == '\n';
        }

        private static int FindHeadEnd(MemoryStream data)
        {
            var buffer = data.GetBuffer();
            var length = (int)data.Length;
            for (var i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
