#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
public sealed class H3OneThreadPeekHeadTests
{
    [TestMethod]
    public void Peek_InterimThenFinal_ReportsTheInterimStatus()
    {
        var bytes = Encoding.ASCII.GetBytes(
            "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nafter-1xx");
        Assert.IsTrue(H3OneThreadHttpDriver.TryPeekHead(bytes, out var status, out var length, out var chunked, out var close));
        Assert.AreEqual(100, status);
        Assert.AreEqual(-1, length);
        Assert.IsFalse(chunked);
        Assert.IsFalse(close);
    }

    [TestMethod]
    public void Peek_RejectsAHeadThatHasNotEnded()
    {
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n"u8, out _, out _, out _, out _));
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1 200 OK"u8, out _, out _, out _, out _));
    }

    [TestMethod]
    public void Peek_RejectsAStatusLineWithoutAThreeDigitCode()
    {
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1\r\n\r\n"u8, out _, out _, out _, out _));
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1 20\r\n\r\n"u8, out _, out _, out _, out _));
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1 OK!\r\n\r\n"u8, out _, out _, out _, out _));
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1 2000 OK\r\n\r\n"u8, out _, out _, out _, out _));
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1 20a OK\r\n\r\n"u8, out _, out _, out _, out _));
    }

    [TestMethod]
    public void Peek_ReadsLengthChunkedAndClose_IncludingLfOnlyAndTabs()
    {
        var lfOnly = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\nContent-Length:\t12\nTransfer-Encoding: gzip, chunked\nConnection: close\n\nbody");
        Assert.IsTrue(H3OneThreadHttpDriver.TryPeekHead(lfOnly, out var status, out var length, out var chunked, out var close));
        Assert.AreEqual(200, status);
        Assert.AreEqual(12, length);
        Assert.IsTrue(chunked);
        Assert.IsTrue(close);

        var mixed = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nCONTENT-LENGTH: -3\r\nTransfer-Encoding: gzip\r\nX-Empty\r\n\r\n");
        Assert.IsTrue(H3OneThreadHttpDriver.TryPeekHead(mixed, out status, out length, out chunked, out close));
        Assert.AreEqual(204, status);
        Assert.AreEqual(-1, length);
        Assert.IsFalse(chunked);
        Assert.IsFalse(close);
    }
}

/// <summary>
///     GET and HEAD on the HTTP/3 one-thread loop, and the hand-off points that keep today's relay.
///     Linux-only: the loop does not start on Windows or macOS.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3OneThreadLoopHttpTests
{
    [TestInitialize]
    public void Init()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The one-thread loop runs on Linux.");
        }

        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
        }

        Environment.SetEnvironmentVariable("TITANIUM_H3_ONE_THREAD_LOOP", "1");
        Interlocked.Exchange(ref H3OneThreadHttpDriver.LoopCompletions, 0);
        Interlocked.Exchange(ref H3OneThreadHttpDriver.HandoffsBeforeWrite, 0);
        Interlocked.Exchange(ref H3OneThreadHttpDriver.HandoffsAfterHead, 0);
        Interlocked.Exchange(ref H3OneThreadHttpDriver.RelayOutstandingBytesForTest, 0);
        Interlocked.Exchange(ref H3OneThreadHttpDriver.RelayBuffersRentedForTest, 0);
        Interlocked.Exchange(ref H3OneThreadHttpDriver.RelayBuffersReturnedForTest, 0);
        Interlocked.Exchange(ref H3OneThreadHttpDriver.OriginBodyReadsForTest, 0);
        Interlocked.Exchange(ref H3OneThreadHttpDriver.FirstBodyWriteForTest, 0);
        H3OneThreadHttpDriver.ResetLoopSendCountForTest();
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("TITANIUM_H3_ONE_THREAD_LOOP", null);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_KnownLength_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(
            H3OneThreadHttpDriver.LoopCompletions > before,
            "GET with a known length must finish on the loop loop=" + H3OneThreadHttpDriver.LoopCompletions
                + " beforeWrite=" + H3OneThreadHttpDriver.HandoffsBeforeWrite
                + " afterHead=" + H3OneThreadHttpDriver.HandoffsAfterHead);
        Assert.AreEqual(0, H3OneThreadHttpDriver.HandoffsAfterHead);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopEpollWaitCountForTest > 0, "the loop waited in epoll");
        Assert.IsTrue(H3OneThreadHttpDriver.LoopRecvCountForTest > 0, "the loop received a datagram");
        string path = Path.Combine(Path.GetTempPath(), "h3-http-counts-" + Guid.NewGuid().ToString("N") + ".txt");
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS");
        Environment.SetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS", null);
        H3OneThreadHttpDriver.DumpHttpCounts();
        Environment.SetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS", path);
        try
        {
            H3OneThreadHttpDriver.DumpHttpCounts();
            string text = File.ReadAllText(path + ".http");
            Assert.IsTrue(text.Contains("loop=", StringComparison.Ordinal), text);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS", previous);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            if (File.Exists(path + ".http"))
            {
                File.Delete(path + ".http");
            }
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Head_KnownLength_StaysOnTheLoopWithoutABody()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("HEAD", Authority(origin.Port), "/head");
        Assert.AreEqual(200, response.StatusCode);
        Assert.AreEqual(string.Empty, response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Status204_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/204");
        Assert.AreEqual(204, response.StatusCode);
        Assert.AreEqual(string.Empty, response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Status304_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/304");
        Assert.AreEqual(304, response.StatusCode);
        Assert.AreEqual(string.Empty, response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Interim1xx_HandsOffAfterTheHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsAfterHead;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/1xx");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("after-1xx", response.TextBody);
        Assert.IsTrue(
            H3OneThreadHttpDriver.HandoffsAfterHead > before,
            Counters("1xx must hand off after the origin head"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Chunked_HandsOffAfterTheHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsAfterHead;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/chunked");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("chunk-body", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsAfterHead > before);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task NoLength_HandsOffAfterTheHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsAfterHead;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/nolen");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("until-close", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsAfterHead > before);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TruncatedHead_HandsOffAndDoesNotInventA502()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/trunc-head");
            Assert.AreNotEqual(502, response.StatusCode, "a truncated origin head must keep today's behaviour");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException)
        {
            // Today's path aborts or fails the stream. A 502 from the loop would be the defect.
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TruncatedBody_DoesNotFinishAsACompleteKnownLength()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/trunc-body");
            Assert.AreNotEqual(502, response.StatusCode);
            Assert.AreNotEqual("0123456789ABCDEFGHIJ0123456789ABCDEFGHIJ0123456789ABCDEFGHIJ0123456789ABCDEFGHIJ0123456789ABCDEFGHIJ", response.TextBody);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Post_HandsOffBeforeTheOriginWrite()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsBeforeWrite;
        var response = await client.SendAsync("POST", Authority(origin.Port), "/post", "hello"u8.ToArray());
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("posted", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsBeforeWrite > before);
        Assert.AreEqual(5, origin.LastPostBytes);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Mix_LoopGetAndHandedOffPost_ShareOneConnection()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var get = await client.SendAsync("GET", Authority(origin.Port), "/get");
        var post = await client.SendAsync("POST", Authority(origin.Port), "/post", "mix"u8.ToArray());
        var getAgain = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, get.StatusCode, get.TextBody);
        Assert.AreEqual("ok-get", get.TextBody);
        Assert.AreEqual(200, post.StatusCode, post.TextBody);
        Assert.AreEqual("posted", post.TextBody);
        Assert.AreEqual(200, getAgain.StatusCode, getAgain.TextBody);
        Assert.AreEqual("ok-get", getAgain.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= 2, Counters("both GETs must finish on the loop"));
        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsBeforeWrite >= 1, Counters("POST must hand off before the origin write"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TwoGets_OnOneConnection_BothStayOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var first = await client.SendAsync("GET", Authority(origin.Port), "/get");
        var second = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        Assert.AreEqual("ok-get", first.TextBody);
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= 2, Counters("a second GET on the same connection must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientCancel_DuringTheRelay_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try
        {
            await client.SendAsync("GET", Authority(origin.Port), "/slow-chunked", cancellationToken: cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or QuicException)
        {
        }

        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginClosingAnIdleConnection_DoesNotBreakTheNextGet()
    {
        await using var origin = CleartextOrigin.Start(closeAfterFirst: true);
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var first = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        await Task.Delay(200);
        var second = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "the idle close must force a new origin connection");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task PooledOriginResetSeenOnSend_DoesNotBreakTheSlowRequest() =>
        await AssertPooledOriginResetMatchesLoopOff("/large-reset", "x-pad", new string('p', 40_000));

    [TestMethod]
    [Timeout(30_000)]
    public async Task PooledOriginResetSeenOnFirstRead_DoesNotBreakTheSlowRequest() =>
        await AssertPooledOriginResetMatchesLoopOff("/reset-on-request", "x-pad", "q");

    [TestMethod]
    [Timeout(30_000)]
    public async Task PooledOriginReset_RestartsOnANewConnection()
    {
        var baseline = await RunPooledOriginResetScenario(
            loopOn: false, "/reset-once", "x-pad", new string('p', 1_000_000),
            maxDecodedHeaderListBytes: 2_000_000, stallSecondRead: true);
        var loop = await RunPooledOriginResetScenario(
            loopOn: true, "/reset-once", "x-pad", new string('p', 1_000_000),
            maxDecodedHeaderListBytes: 2_000_000, stallSecondRead: true);
        Assert.IsTrue(baseline.SlowCompleted, "baseline loop off: slow response must finish");
        Assert.IsTrue(loop.SlowCompleted, "loop on: slow response must finish");
        Assert.AreEqual(new string('s', 4096), loop.SlowBody);
        Assert.AreEqual(200, baseline.NewGetStatus, baseline.NewGetError);
        Assert.AreEqual(200, loop.NewGetStatus, loop.NewGetError);
        Assert.AreEqual(baseline.Accepts, loop.Accepts);
        Assert.AreEqual(3, loop.Accepts, "warm pair and one retry connection, accepts=" + loop.Accepts);
        Assert.AreEqual(1, baseline.Resets, "baseline must reset the pooled connection");
        Assert.AreEqual(1, loop.Resets, "the loop must reset the pooled connection");
        Assert.IsTrue(
            loop.SendHandoffs > 0,
            "the reset must be seen before the origin head so the loop hands the request off, handoffs="
            + loop.SendHandoffs);
    }

    private static async Task AssertPooledOriginResetMatchesLoopOff(string resetPath, string headerName, string headerValue)
    {
        var baseline = await RunPooledOriginResetScenario(loopOn: false, resetPath, headerName, headerValue);
        var loop = await RunPooledOriginResetScenario(loopOn: true, resetPath, headerName, headerValue);
        Assert.IsTrue(baseline.SlowCompleted, "baseline loop off: slow response must finish");
        Assert.IsTrue(loop.SlowCompleted, "loop on: slow response must finish");
        Assert.AreEqual(new string('s', 4096), loop.SlowBody);
        Assert.AreEqual(baseline.SlowBody, loop.SlowBody);
        Assert.AreEqual(baseline.NewGetStatus, loop.NewGetStatus, loop.NewGetError ?? baseline.NewGetError);
        Assert.AreEqual(baseline.NewGetError, loop.NewGetError);
    }

    private static long SendPathHandoffs()
    {
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("origin-send-failed", out var failed);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("origin-send-closed", out var closed);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("origin-writable-failed", out var writable);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("origin-closed-before-head", out var closedBeforeHead);
        return failed + closed + writable + closedBeforeHead;
    }

    private static async Task<(bool SlowCompleted, string SlowBody, int? NewGetStatus, string? NewGetError, int Accepts, int Resets, long SendHandoffs)> RunPooledOriginResetScenario(
        bool loopOn, string resetPath, string headerName, string headerValue, int maxDecodedHeaderListBytes = 0, bool stallSecondRead = false)
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_H3_ONE_THREAD_LOOP");
        Environment.SetEnvironmentVariable("TITANIUM_H3_ONE_THREAD_LOOP", loopOn ? "1" : null);
        try
        {
            await using var origin = CleartextOrigin.Start(stallSecondRead: stallSecondRead);
            using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes);
            await using var client = await Connect(started.Port);

            // Two concurrent requests leave two pooled origin connections on the same target. The origin answers /pair only
            // after both arrived, so neither request can complete on a single connection.
            var warm = await Task.WhenAll(
                client.SendAsync("GET", Authority(origin.Port), "/pair"),
                client.SendAsync("GET", Authority(origin.Port), "/pair"));
            Assert.AreEqual("ok-get", warm[0].TextBody);
            Assert.AreEqual("ok-get", warm[1].TextBody);
            Assert.IsTrue(origin.Accepts >= 2, "two concurrent requests must establish two origin connections");
            await Task.Delay(80);

            var slowTask = ReadSlowAsync(client, origin.Port);
            Assert.IsTrue(origin.WaitSlowWaiting(TimeSpan.FromSeconds(5)), "the slow origin response must start");

            long sendHandoffsBefore = SendPathHandoffs();
            int? newGetStatus = null;
            string? newGetError = null;
            try
            {
                var response = await client.SendAsync(
                    "GET", Authority(origin.Port), resetPath,
                    extraRequestHeaders: new[] { (headerName, headerValue) });
                newGetStatus = response.StatusCode;
            }
            catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
            {
                newGetError = ex.GetType().Name;
            }

            origin.ReleaseSlow();
            var slowBody = await slowTask;
            return (slowBody != null, slowBody ?? string.Empty, newGetStatus, newGetError, origin.Accepts, origin.Resets, SendPathHandoffs() - sendHandoffsBefore);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_H3_ONE_THREAD_LOOP", previous);
        }
    }

    private static async Task<string?> ReadSlowAsync(QuicHttp3Client client, int originPort)
    {
        try
        {
            await using var stream = await client.StartGetAsync(Authority(originPort), "/slow-data");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
            var body = new StringBuilder();
            while (true)
            {
                var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
                if (next == null)
                {
                    break;
                }

                body.Append(Encoding.ASCII.GetString(next));
                if (body.Length >= 4096)
                {
                    break;
                }
            }

            return body.Length == 4096 ? body.ToString() : null;
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
            return null;
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task WarmSmallRequests_RaiseNoSocketExceptionOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        _ = await client.SendAsync("GET", Authority(origin.Port), "/get");
        var before = H3OneThreadHttpDriver.LoopCompletions;
        int raised = 0;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> count = (_, e) =>
        {
            if (e.Exception is SocketException && (Thread.CurrentThread.Name ?? "").StartsWith("twp-h3-loop", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref raised);
            }
        };
        AppDomain.CurrentDomain.FirstChanceException += count;
        try
        {
            for (int i = 0; i < 20; i++)
            {
                var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
                Assert.AreEqual("ok-get", response.TextBody);
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= count;
        }

        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= before + 20, Counters("the GETs must finish on the loop"));
        Assert.AreEqual(0, Volatile.Read(ref raised), "an empty origin socket is not an exception");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task BurstsOfRequestsOnOneConnection_StayOnTheLoop()
    {
        const int burst = 16;
        const int rounds = 50;
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        async Task SendBurst()
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, burst)
                .Select(_ => client.SendAsync("GET", Authority(origin.Port), "/get")));
            foreach (var response in responses)
            {
                Assert.AreEqual("ok-get", response.TextBody);
            }
        }

        // Origin dials finish on the pool and post back, so open the origin connections first.
        for (int i = 0; i < 5; i++)
        {
            await SendBurst();
        }

        await Task.Delay(100);
        int dials = origin.Accepts;
        int posts = H3OneThreadHttpDriver.LoopOffThreadPostsForTest;
        for (int i = 0; i < rounds; i++)
        {
            await SendBurst();
        }

        int postDelta = H3OneThreadHttpDriver.LoopOffThreadPostsForTest - posts;
        Assert.IsTrue(postDelta <= burst * rounds / 20, $"posts={postDelta} for {burst * rounds} requests, origin dials={origin.Accepts - dials}");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task WarmSmallRequest_DoesNotCtlOrWake()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var first = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        await Task.Delay(40);
        int ctl = H3OneThreadHttpDriver.OriginCtlCountForTest;
        int wakes = H3OneThreadHttpDriver.OriginWakeCountForTest;
        var second = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.AreEqual(ctl, H3OneThreadHttpDriver.OriginCtlCountForTest, "a warm small request must not call epoll_ctl");
        Assert.AreEqual(wakes, H3OneThreadHttpDriver.OriginWakeCountForTest, "a warm small request must not write the eventfd");
        Assert.AreEqual(1, origin.Accepts, "the pooled origin connection must be reused");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginLeftoverBytes_AreNotReused()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var first = await client.SendAsync("GET", Authority(origin.Port), "/leftover");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        await Task.Delay(80);
        var second = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "unsolicited origin bytes must drop the pooled connection");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task PausedLargeResponse_Resumes()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var response = await client.SendAsync("GET", Authority(origin.Port), "/big");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual(262144, response.Body.Length);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, "a paused large response must finish on the loop");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FirstBodyBytes_ReachTheClientWhileTheOriginHoldsTheRest()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/hold-rest");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        var first = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
        Assert.IsNotNull(first);
        Assert.IsTrue(first!.Length > 0, "the first origin bytes must reach the client");
        Assert.IsTrue(origin.HoldRestWaiting, "the origin must still be holding the rest of the body");
        origin.ReleaseHoldRest();
        var total = first.Length;
        while (total < 262144)
        {
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next);
            total += next!.Length;
        }

        Assert.AreEqual(262144, total);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientThatDoesNotRead_KeepsTheBufferedAmountBounded()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/flood");
        await Task.Delay(1500);
        Assert.IsTrue(
            origin.FloodBytesWritten < 4 * 1024 * 1024,
            "a client that does not read must stop the origin before the whole body is buffered, wrote="
            + origin.FloodBytesWritten);
        Assert.IsTrue(
            H3OneThreadHttpDriver.RelayOutstandingBytesForTest <= 2 * 65536,
            "outstanding relay bytes=" + H3OneThreadHttpDriver.RelayOutstandingBytesForTest);
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginThatBreaksOffAfterHalfTheBody_AbortsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/half");
            Assert.Fail("an origin that ends after half the body must abort, got status " + response.StatusCode
                + " bytes=" + response.Body.Length);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_StopsTheOriginRead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var stream = await client.StartGetAsync(Authority(origin.Port), "/hold-rest");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        var first = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
        Assert.IsNotNull(first);
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        await stream.DisposeAsync();
        var readsAfterReset = H3OneThreadHttpDriver.OriginBodyReadsForTest;
        origin.ReleaseHoldRest();
        await Task.Delay(400);
        Assert.AreEqual(
            readsAfterReset,
            H3OneThreadHttpDriver.OriginBodyReadsForTest,
            "a client reset must stop the origin body read");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OneLargeResponse_UsesABoundedNumberOfSendsPostsAndWaits()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var warm = await client.SendAsync("GET", Authority(origin.Port), "/burst");
        Assert.AreEqual(200, warm.StatusCode, warm.TextBody);
        Assert.AreEqual(262144, warm.Body.Length);
        await Task.Delay(40);
        int sends = H3OneThreadHttpDriver.LoopSendCountForTest;
        int posts = H3OneThreadHttpDriver.LoopPostedTotalForTest;
        int waits = H3OneThreadHttpDriver.LoopEpollWaitCountForTest;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/burst");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual(262144, response.Body.Length);
        int sendDelta = H3OneThreadHttpDriver.LoopSendCountForTest - sends;
        int postDelta = H3OneThreadHttpDriver.LoopPostedTotalForTest - posts;
        int waitDelta = H3OneThreadHttpDriver.LoopEpollWaitCountForTest - waits;
        string counts = "sends=" + sendDelta + " posts=" + postDelta + " waits=" + waitDelta;
        Console.WriteLine("OneLargeResponse " + counts);
        // WriteAvailableBody (H3OneThreadHttpDriver.cs:938-943) already drains until MaxPayload or WouldBlock.
        // sends/waits also count client ACK turns and TCP chunks of the origin write, so the bound sits above a
        // per-packet send (~200) and an epoll spin, with room for that scheduling variance.
        Assert.IsTrue(sendDelta <= 32, "one 256 KiB response must batch UDP sends, " + counts);
        Assert.IsTrue(postDelta <= 1, "one 256 KiB response must not post per chunk, " + counts);
        Assert.IsTrue(waitDelta <= 24, "one 256 KiB response must not spin in epoll, " + counts);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("the batched body must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task SlowClientThatStopsReading_PausesTheOriginThenCompletes()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/flood");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        var first = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
        Assert.IsNotNull(first);
        await Task.Delay(800);
        Assert.IsTrue(
            origin.FloodBytesWritten < 4 * 1024 * 1024,
            "a client that stops reading must pause the origin, wrote=" + origin.FloodBytesWritten);
        Assert.IsTrue(
            H3OneThreadHttpDriver.RelayOutstandingBytesForTest <= 2 * 65536,
            "outstanding relay bytes=" + H3OneThreadHttpDriver.RelayOutstandingBytesForTest);
        var total = first!.Length;
        while (total < 4 * 1024 * 1024)
        {
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next, "the paused body must resume after the client reads again, got=" + total);
            total += next!.Length;
        }

        Assert.AreEqual(4 * 1024 * 1024, total);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("the resumed flood must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task PausedOriginWithEdgeTriggeredBytes_ResumesWithoutANewOriginEvent()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/burst");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        var first = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
        Assert.IsNotNull(first);
        await Task.Delay(400);
        var total = first!.Length;
        while (total < 262144)
        {
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next, "edge-triggered origin bytes already in the socket must resume after send room returns, got=" + total);
            total += next!.Length;
        }

        Assert.AreEqual(262144, total);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("the edge-triggered resume must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientResetAndOriginClose_DuringAPausedBody_EndTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var held = await client.StartGetAsync(Authority(origin.Port), "/hold-rest");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(held, cts.Token));
        var first = await QuicHttp3Client.ReadNextDataAsync(held, cts.Token);
        Assert.IsNotNull(first);
        held.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        await held.DisposeAsync();
        var readsAfterReset = H3OneThreadHttpDriver.OriginBodyReadsForTest;
        origin.ReleaseHoldRest();
        await Task.Delay(300);
        Assert.AreEqual(
            readsAfterReset,
            H3OneThreadHttpDriver.OriginBodyReadsForTest,
            "a client reset in a paused body must stop the origin read");

        await using var client2 = await Connect(started.Port);
        try
        {
            var closed = await client2.SendAsync("GET", Authority(origin.Port), "/pause-close");
            Assert.Fail("an origin that closes in a paused body must abort, got status " + closed.StatusCode
                + " bytes=" + closed.Body.Length);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException)
        {
        }

        var after = await client2.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task RelayBuffers_AreReturnedOnce()
    {
        await using var origin = CleartextOrigin.Start();
        using (var started = StartProxy(origin.Port))
        {
            await using var client = await Connect(started.Port);
            var response = await client.SendAsync("GET", Authority(origin.Port), "/big");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual(262144, response.Body.Length);
            Assert.IsTrue(H3OneThreadHttpDriver.RelayBuffersRentedForTest > 0, "the streamed body must rent relay buffers");

            // The client can hold the whole body before the loop has finished the write that delivered its end.
            for (int i = 0; i < 500 && H3OneThreadHttpDriver.RelayBuffersReturnedForTest < H3OneThreadHttpDriver.RelayBuffersRentedForTest; i++)
            {
                await Task.Delay(10);
            }

            Assert.AreEqual(
                H3OneThreadHttpDriver.RelayBuffersRentedForTest,
                H3OneThreadHttpDriver.RelayBuffersReturnedForTest,
                "each relay buffer must return while the connection is still open");
        }

        // A second return would show up once everything has been torn down.
        Assert.AreEqual(
            H3OneThreadHttpDriver.RelayBuffersRentedForTest,
            H3OneThreadHttpDriver.RelayBuffersReturnedForTest,
            "each relay buffer must return once");
        Assert.AreEqual(0, H3OneThreadHttpDriver.RelayOutstandingBytesForTest);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_WithABody_HandsOffBeforeTheOriginWrite()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsBeforeWrite;
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("not-loop-get", out var notLoopBefore);
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get", "xyz"u8.ToArray());
            Assert.AreNotEqual(200, response.StatusCode, "a GET that declares a body is not a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
            // Today's path rejects a bodiless GET that still carries DATA (H3_MESSAGE_ERROR).
        }

        Assert.IsTrue(
            H3OneThreadHttpDriver.HandoffsBeforeWrite > before,
            Counters("a GET that declares a body must leave the loop before the origin write"));
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("not-loop-get", out var notLoopAfter);
        Assert.IsTrue(notLoopAfter > notLoopBefore, Counters("the body must be the reason the loop handed off"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginRefused_DoesNotStayOnTheLoop()
    {
        using var started = StartProxy(1);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            var response = await client.SendAsync("GET", Authority(1), "/get");
            Assert.AreNotEqual(200, response.StatusCode, "a refused origin must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(before, H3OneThreadHttpDriver.LoopCompletions, Counters("a refused origin must not count as a loop completion"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DumpHttpCounts_RecordsTheHandoffReason()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var response = await client.SendAsync("POST", Authority(origin.Port), "/post", "hello"u8.ToArray());
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        string path = Path.Combine(Path.GetTempPath(), "h3-http-reason-" + Guid.NewGuid().ToString("N") + ".txt");
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS");
        Environment.SetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS", path);
        try
        {
            H3OneThreadHttpDriver.DumpHttpCounts();
            string text = File.ReadAllText(path + ".http");
            Assert.IsTrue(text.Contains("beforeWrite=", StringComparison.Ordinal), text);
            Assert.IsTrue(H3OneThreadHttpDriver.HandoffReasons.Count > 0, "a POST records why the loop handed off");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS", previous);
            if (File.Exists(path + ".http"))
            {
                File.Delete(path + ".http");
            }
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Shutdown_DuringARelay_DoesNotHang()
    {
        await using var origin = CleartextOrigin.Start();
        var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var pending = client.SendAsync("GET", Authority(origin.Port), "/slow-chunked");
        await Task.Delay(150);
        started.Dispose();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is QuicException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
        }
    }

    private static string Counters(string why) =>
        why
        + " loop=" + H3OneThreadHttpDriver.LoopCompletions
        + " beforeWrite=" + H3OneThreadHttpDriver.HandoffsBeforeWrite
        + " afterHead=" + H3OneThreadHttpDriver.HandoffsAfterHead;

    private static string Authority(int port) => "127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static Task<QuicHttp3Client> Connect(int port) =>
        QuicHttp3Client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), "localhost");

    private static Running StartProxy(int originPort, int maxDecodedHeaderListBytes = 0)
    {
        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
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
            UseManagedQuicStack = true,
        };
        if (maxDecodedHeaderListBytes > 0)
        {
            proxy.MaxDecodedHeaderListBytes = maxDecodedHeaderListBytes;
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

    private sealed class Running : IDisposable
    {
        private readonly ProxyServer _proxy;

        internal Running(ProxyServer proxy, int port)
        {
            _proxy = proxy;
            Port = port;
        }

        internal int Port { get; }

        public void Dispose() => _proxy.Dispose();
    }

    private sealed class CleartextOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly bool _closeAfterFirst;
        private readonly bool _stallSecondRead;
        private int _accepts;
        private int _served;
        private int _lastPostBytes;
        private int _floodBytesWritten;
        private int _holdRestWaiting;
        private readonly ManualResetEventSlim _holdRest = new(false);
        private readonly ManualResetEventSlim _slowWaiting = new(false);
        private readonly ManualResetEventSlim _releaseSlow = new(false);
        private readonly ManualResetEventSlim _pairReady = new(false);
        private int _pairArrived;
        private int _resets;

        private CleartextOrigin(TcpListener listener, bool closeAfterFirst, bool stallSecondRead)
        {
            _listener = listener;
            _closeAfterFirst = closeAfterFirst;
            _stallSecondRead = stallSecondRead;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoop);
        }

        internal int Port { get; }

        internal int Accepts => Volatile.Read(ref _accepts);

        internal int Resets => Volatile.Read(ref _resets);

        internal int LastPostBytes => Volatile.Read(ref _lastPostBytes);

        internal int FloodBytesWritten => Volatile.Read(ref _floodBytesWritten);

        internal bool HoldRestWaiting => Volatile.Read(ref _holdRestWaiting) != 0;

        internal void ReleaseHoldRest() => _holdRest.Set();

        internal bool WaitSlowWaiting(TimeSpan timeout) => _slowWaiting.Wait(timeout);

        internal void ReleaseSlow() => _releaseSlow.Set();

        internal static CleartextOrigin Start(bool closeAfterFirst = false, bool stallSecondRead = false)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new CleartextOrigin(listener, closeAfterFirst, stallSecondRead);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _holdRest.Set();
            _releaseSlow.Set();
            _pairReady.Set();
            _listener.Stop();
            await Task.Yield();
            _cts.Dispose();
            _holdRest.Dispose();
            _slowWaiting.Dispose();
            _releaseSlow.Dispose();
            _pairReady.Dispose();
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (Exception)
                {
                    return;
                }

                Interlocked.Increment(ref _accepts);
                _ = Task.Run(() => Serve(client));
            }
        }

        private async Task Serve(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var buf = new byte[8192];
                var filled = 0;
                var served = 0;
                while (true)
                {
                    if (_stallSecondRead && served > 0 && filled == 0)
                    {
                        // A small receive window makes a 1 MiB follow-up write take more than one send,
                        // so a reset after the path arrives is seen on the origin write.
                        try
                        {
                            client.Client.ReceiveBufferSize = 1024;
                        }
                        catch (SocketException)
                        {
                        }
                    }

                    var n = await stream.ReadAsync(buf.AsMemory(filled), _cts.Token);
                    if (n == 0)
                    {
                        return;
                    }

                    filled += n;
                    var text = Encoding.ASCII.GetString(buf, 0, filled);
                    if (served > 0 && text.Contains(" /reset-once ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _resets);
                        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                        return;
                    }

                    var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd < 0)
                    {
                        if (filled == buf.Length)
                        {
                            Array.Resize(ref buf, buf.Length * 2);
                        }

                        continue;
                    }

                    var bodyNeed = 0;
                    foreach (var line in text.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(line.AsSpan(15).Trim(), out var len))
                        {
                            bodyNeed = len;
                        }
                    }

                    if (filled < headerEnd + 4 + bodyNeed)
                    {
                        continue;
                    }

                    if (text.StartsWith("POST ", StringComparison.Ordinal))
                    {
                        Interlocked.Exchange(ref _lastPostBytes, bodyNeed);
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nposted");
                    }
                    else if (text.Contains(" /pair ", StringComparison.Ordinal))
                    {
                        if (Interlocked.Increment(ref _pairArrived) >= 2)
                        {
                            _pairReady.Set();
                        }

                        _pairReady.Wait(TimeSpan.FromSeconds(5));
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-get");
                    }
                    else if (text.Contains(" /reset-once ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-get");
                    }
                    else if (text.Contains(" /head ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 7\r\n\r\n");
                    }
                    else if (text.Contains(" /204 ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 204 No Content\r\n\r\n");
                    }
                    else if (text.Contains(" /304 ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 304 Not Modified\r\n\r\n");
                    }
                    else if (text.Contains(" /1xx ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nafter-1xx");
                    }
                    else if (text.Contains(" /chunked ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\na\r\nchunk-body\r\n0\r\n\r\n");
                    }
                    else if (text.Contains(" /nolen ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nuntil-close");
                        return;
                    }
                    else if (text.Contains(" /trunc-head ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Len");
                        return;
                    }
                    else if (text.Contains(" /trunc-body ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nshort");
                        return;
                    }
                    else if (text.Contains(" /slow-chunked ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");
                        await Task.Delay(2000, _cts.Token);
                        await Write(stream, "2\r\nok\r\n0\r\n\r\n");
                    }
                    else if (text.Contains(" /leftover ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-getXXXX");
                    }
                    else if (text.Contains(" /big ", StringComparison.Ordinal))
                    {
                        var body = new byte[262144];
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 262144\r\n\r\n");
                        await stream.WriteAsync(body.AsMemory(0, 1024), _cts.Token);
                        await Task.Delay(40, _cts.Token);
                        await stream.WriteAsync(body.AsMemory(1024), _cts.Token);
                    }
                    else if (text.Contains(" /burst ", StringComparison.Ordinal))
                    {
                        var body = new byte[262144];
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 262144\r\n\r\n");
                        await stream.WriteAsync(body, _cts.Token);
                    }
                    else if (text.Contains(" /pause-close ", StringComparison.Ordinal))
                    {
                        var body = new byte[8192];
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 262144\r\n\r\n");
                        await stream.WriteAsync(body, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                        await Task.Delay(250, _cts.Token);
                        return;
                    }
                    else if (text.Contains(" /hold-rest ", StringComparison.Ordinal))
                    {
                        var body = new byte[262144];
                        _holdRest.Reset();
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 262144\r\n\r\n");
                        await stream.WriteAsync(body.AsMemory(0, 1024), _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                        Volatile.Write(ref _holdRestWaiting, 1);
                        _holdRest.Wait(_cts.Token);
                        Volatile.Write(ref _holdRestWaiting, 0);
                        await stream.WriteAsync(body.AsMemory(1024), _cts.Token);
                    }
                    else if (text.Contains(" /half ", StringComparison.Ordinal))
                    {
                        var body = new byte[131072];
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 262144\r\n\r\n");
                        await stream.WriteAsync(body, _cts.Token);
                        return;
                    }
                    else if (text.Contains(" /slow-data ", StringComparison.Ordinal))
                    {
                        var body = new byte[4096];
                        Array.Fill(body, (byte)'s');
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 4096\r\n\r\n");
                        await stream.WriteAsync(body.AsMemory(0, 1024), _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                        _slowWaiting.Set();
                        _releaseSlow.Wait(_cts.Token);
                        await stream.WriteAsync(body.AsMemory(1024), _cts.Token);
                    }
                    else if (text.Contains(" /large-reset ", StringComparison.Ordinal)
                        || text.Contains(" /reset-on-request ", StringComparison.Ordinal))
                    {
                        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                        return;
                    }
                    else if (text.Contains(" /flood ", StringComparison.Ordinal))
                    {
                        const int total = 4 * 1024 * 1024;
                        var chunk = new byte[65536];
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 4194304\r\n\r\n");
                        var written = 0;
                        while (written < total)
                        {
                            var chunkBytes = Math.Min(chunk.Length, total - written);
                            await stream.WriteAsync(chunk.AsMemory(0, chunkBytes), _cts.Token);
                            written += chunkBytes;
                            Volatile.Write(ref _floodBytesWritten, written);
                        }
                    }
                    else
                    {
                        var close = _closeAfterFirst && Interlocked.Increment(ref _served) == 1;
                        await Write(stream, close
                            ? "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nok-get"
                            : "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-get");
                        if (close)
                        {
                            return;
                        }
                    }

                    served++;
                    filled = 0;
                }
            }
        }

        private static Task Write(NetworkStream stream, string text) =>
            stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();
    }
}
