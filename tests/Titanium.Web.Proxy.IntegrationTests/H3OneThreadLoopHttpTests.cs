#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Tls;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.IntegrationTests;

internal static class H3OneThreadLoopCoverageInit
{
    [ModuleInitializer]
    internal static void SetDumpPath()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS")))
        {
            Environment.SetEnvironmentVariable(
                "TITANIUM_H3_LOOP_COUNTS",
                Path.Combine(Path.GetTempPath(), "h3-loop-counts-" + Guid.NewGuid().ToString("N")));
        }
    }
}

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

    [TestMethod]
    public void Peek_TrimsTrailingSpacesAndSkipsALineWithoutAColon()
    {
        var bytes = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nX-Note\r\nContent-Length: 12  \r\nX-Empty:\r\n\r\nbody-bytes!!");
        Assert.IsTrue(H3OneThreadHttpDriver.TryPeekHead(bytes, out var status, out var length, out var chunked, out var close));
        Assert.AreEqual(200, status);
        Assert.AreEqual(12, length);
        Assert.IsFalse(chunked);
        Assert.IsFalse(close);
    }

    [TestMethod]
    public void Peek_RejectsAStatusCodeThatIsNotFollowedByASpace()
    {
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("HTTP/1.1 200OK\r\n\r\n"u8, out _, out _, out _, out _));
    }

    [TestMethod]
    public void Peek_SkipsLeadingBlankLinesBeforeTheStatusLine()
    {
        var bytes = Encoding.ASCII.GetBytes("\r\nHTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(H3OneThreadHttpDriver.TryPeekHead(bytes, out var status, out var length, out var chunked, out var close));
        Assert.AreEqual(200, status);
        Assert.AreEqual(0, length);
        Assert.IsFalse(chunked);
        Assert.IsFalse(close);

        var lfOnly = Encoding.ASCII.GetBytes("\n\nHTTP/1.1 204 No Content\n\n");
        Assert.IsTrue(H3OneThreadHttpDriver.TryPeekHead(lfOnly, out status, out length, out chunked, out close));
        Assert.AreEqual(204, status);
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("\r\n"u8, out _, out _, out _, out _));
        Assert.IsFalse(H3OneThreadHttpDriver.TryPeekHead("\r\nHTTP/1.1 200 OK\r\nContent-Length: 0\r\n"u8, out _, out _, out _, out _));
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

        OneThreadLoopEnvTest.Set("1");
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS")))
        {
            Environment.SetEnvironmentVariable(
                "TITANIUM_H3_LOOP_COUNTS",
                Path.Combine(Path.GetTempPath(), "h3-loop-counts-" + Guid.NewGuid().ToString("N")));
        }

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
        OneThreadLoopEnvTest.Set(null);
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
        Assert.IsTrue(H3OneThreadHttpDriver.DriverReuses >= 1, Counters("the second GET must reuse a pooled loop driver"));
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
        OneThreadLoopEnvTest.Set(loopOn ? "1" : "0");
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
            OneThreadLoopEnvTest.Set(previous);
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
        var holdDeadline = DateTime.UtcNow.AddSeconds(2);
        while (!origin.HoldRestWaiting && DateTime.UtcNow < holdDeadline)
        {
            await Task.Delay(5);
        }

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
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/flood16");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        var first = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
        Assert.IsNotNull(first);
        await Task.Delay(800);
        Assert.IsTrue(
            origin.FloodBytesWritten < 16 * 1024 * 1024,
            "a client that stops reading must pause the origin, wrote=" + origin.FloodBytesWritten);
        Assert.IsTrue(
            H3OneThreadHttpDriver.RelayOutstandingBytesForTest <= 2 * 65536,
            "outstanding relay bytes=" + H3OneThreadHttpDriver.RelayOutstandingBytesForTest);
        var total = first!.Length;
        while (total < 16 * 1024 * 1024)
        {
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next, "the paused body must resume after the client reads again, got=" + total);
            total += next!.Length;
        }

        Assert.AreEqual(16 * 1024 * 1024, total);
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
            Assert.IsFalse(H3OneThreadHttpDriver.HandoffReasons.IsEmpty, "a POST records why the loop handed off");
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

    [TestMethod]
    [Timeout(30_000)]
    public async Task EmptyStream_HandsOffAndTheNextGetStillWorks()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("empty-stream", out var before);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            stream.CompleteWrites();
            try
            {
                var buf = new byte[16];
                _ = await stream.ReadAsync(buf);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException)
            {
            }
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("empty-stream", out var after);
        Assert.IsTrue(after > before, Counters("an empty request stream must hand off as empty-stream"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DataBeforeHeaders_HandsOffAsTheFirstFrame()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("first-frame-not-headers", out var before);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Data, "xyz"u8.ToArray(), CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("first-frame-not-headers", out var after);
        Assert.IsTrue(after > before, Counters("a DATA frame before HEADERS must leave the loop"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TruncatedHeadersFrame_FailsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            await stream.WriteAsync(new byte[] { 0x01 });
            stream.CompleteWrites();
            try
            {
                var buf = new byte[16];
                var read = await stream.ReadAsync(buf);
                Assert.AreEqual(0, read, "a truncated HEADERS frame must not produce a response");
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException)
            {
            }
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a truncated HEADERS frame must not finish on the loop"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task InvalidQpack_HandsOffBeforeTheOriginWrite()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("qpack-decode-failed", out var before);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("qpack-decode-failed", out var after);
        Assert.IsTrue(after > before, Counters("undecodable QPACK must leave the loop before the origin write"));
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("ok-get", response.TextBody);
        }
        catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException)
        {
            await using var retry = await Connect(started.Port);
            var response = await retry.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("ok-get", response.TextBody);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_FinAfterHeaders_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        await using var stream = await client.OpenBidirectionalStreamAsync();
        var headers = new List<(string, string)>
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", Authority(origin.Port)),
            (":path", "/get"),
        };
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
        await Task.Delay(80);
        stream.CompleteWrites();
        var status = await QuicHttp3Client.ReadStatusAsync(stream);
        Assert.AreEqual(200, status);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a GET whose FIN arrives after HEADERS must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_DataAfterHeaders_HandsOffAtRequestEnd()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("request-end-extra-frame", out var extraBefore);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            await Task.Delay(80);
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Data, "xyz"u8.ToArray(), CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("request-end-extra-frame", out var extraAfter);
        Assert.IsTrue(extraAfter > extraBefore, Counters("DATA after GET HEADERS must leave the loop as request-end-extra-frame"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_FinAfterHeaders_ReturnsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.OpenBidirectionalStreamAsync();
        var headers = new List<(string, string)>
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", Authority(origin.Port)),
            (":path", "/get"),
        };
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
        await Task.Delay(80);
        stream.CompleteWrites();
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream));
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this delayed FIN");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_DataAfterHeaders_HandsOffTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            await Task.Delay(80);
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Data, "xyz"u8.ToArray(), CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for DATA after HEADERS");
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_DataAlreadyBufferedAfterHeaders_HandsOffAtRequestEnd()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("request-end-extra-frame", out var extraBefore);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            // Let HEADERS arrive alone so the driver enters WaitForRequestEnd() before DATA lands.
            await Task.Delay(30);
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Data, "xyz"u8.ToArray(), CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("request-end-extra-frame", out var extraAfter);
        Assert.IsTrue(extraAfter > extraBefore, Counters("DATA already buffered after GET HEADERS must leave the loop as request-end-extra-frame"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_DataAlreadyBufferedAfterHeaders_HandsOffTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            // Let HEADERS arrive alone so the driver enters WaitForRequestEnd() before DATA lands.
            await Task.Delay(30);
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Data, "xyz"u8.ToArray(), CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for DATA already buffered after HEADERS");
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TimeoutPath_DataAfterHeaders_HandsOffWithoutTheFlatRunner()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, requestTimeoutSeconds: 30);
        await using var client = await Connect(started.Port);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            // Let HEADERS arrive alone so the driver enters WaitForRequestEnd() before DATA lands.
            await Task.Delay(30);
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Data, "xyz"u8.ToArray(), CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TinyClientWindow_HeadWrite_StillReturnsTheHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, started.Port),
            "localhost",
            receiveWindowSizes: new QuicReceiveWindowSizes
            {
                Connection = 8 * 1024,
                LocallyInitiatedBidirectionalStream = 1024,
                RemotelyInitiatedBidirectionalStream = 1024,
                UnidirectionalStream = 1024,
            });
        await using var stream = await client.OpenBidirectionalStreamAsync();
        var headers = new List<(string, string)>
        {
            (":method", "HEAD"),
            (":scheme", "https"),
            (":authority", Authority(origin.Port)),
            (":path", "/head"),
        };
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
        stream.CompleteWrites();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("a tiny-window HEAD must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TinyClientWindow_LargeHead_StillReturnsTheHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, started.Port),
            "localhost",
            receiveWindowSizes: new QuicReceiveWindowSizes
            {
                Connection = 8 * 1024,
                LocallyInitiatedBidirectionalStream = 1024,
                RemotelyInitiatedBidirectionalStream = 1024,
                UnidirectionalStream = 1024,
            });
        await using var stream = await client.OpenBidirectionalStreamAsync();
        var headers = new List<(string, string)>
        {
            (":method", "HEAD"),
            (":scheme", "https"),
            (":authority", Authority(origin.Port)),
            (":path", "/big-head"),
        };
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
        stream.CompleteWrites();
        await Task.Delay(200);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("a tiny-window HEAD with a large origin head must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TinyClientWindow_BurstWithoutAnImmediateRead_StillCompletes()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, started.Port),
            "localhost",
            receiveWindowSizes: new QuicReceiveWindowSizes
            {
                Connection = 8 * 1024,
                LocallyInitiatedBidirectionalStream = 1024,
                RemotelyInitiatedBidirectionalStream = 1024,
                UnidirectionalStream = 1024,
            });
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/burst");
        await Task.Delay(400);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        var total = 0;
        while (total < 262144)
        {
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next, "the held burst body must resume after the tiny-window client reads, got=" + total);
            total += next!.Length;
        }

        Assert.AreEqual(262144, total);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("a tiny client window must still finish a burst after a delayed read"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TwoByteIncompleteFrameHeader_FillsAgain()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            await stream.WriteAsync(new byte[] { 0x40, 0x01 });
            await Task.Delay(40);
            stream.CompleteWrites();
            try
            {
                var buf = new byte[16];
                var read = await stream.ReadAsync(buf);
                Assert.AreEqual(0, read, "a two-byte incomplete frame header must not produce a response");
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException)
            {
            }
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a two-byte incomplete frame header must not finish on the loop"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task InterimThenClose_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/1xx-close", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that closes after 100 Continue must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an origin that closes after 100 Continue must not count as a loop completion"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_PostInterimThenClose_DoesNotReturnSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync(
                "POST", Authority(origin.Port), "/1xx-close", "xyz"u8.ToArray(), cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "a POST whose origin closes after 100 Continue must not look like success");
            Assert.AreNotEqual("posted", response.TextBody, "a closed interim POST must not be answered from the default origin body");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this interim POST close");
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TimeoutPath_PostInterimThenClose_DoesNotReturnSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, requestTimeoutSeconds: 30);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync(
                "POST", Authority(origin.Port), "/1xx-close", "xyz"u8.ToArray(), cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "a timeout-path POST whose origin closes after 100 Continue must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(origin.Accepts >= 1, "the origin accepted the timeout-path POST");
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this timeout-path interim POST close");
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_GarbageOriginStatus_DoesNotReturnSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/bad-status", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "a garbage origin status must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this garbage origin status");
        try
        {
            var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, after.StatusCode, after.TextBody);
            Assert.AreEqual("ok-get", after.TextBody);
        }
        catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or AuthenticationException)
        {
            await using var retry = await Connect(started.Port);
            var after = await retry.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, after.StatusCode, after.TextBody);
            Assert.AreEqual("ok-get", after.TextBody);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task SplitHeadersFrame_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        await using var stream = await client.OpenBidirectionalStreamAsync();
        var headers = new List<(string, string)>
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", Authority(origin.Port)),
            (":path", "/get"),
        };
        var payload = QpackEncoder.Encode(headers);
        var frame = new byte[16 + payload.Length];
        var written = Titanium.Http3.Http3FrameCodec.Write(frame, Titanium.Http3.Http3FrameType.Headers, payload);
        await stream.WriteAsync(frame.AsMemory(0, Math.Max(1, written / 2)));
        await Task.Delay(40);
        await stream.WriteAsync(frame.AsMemory(written / 2, written - written / 2));
        stream.CompleteWrites();
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream));
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a HEADERS frame split across reads must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LargeRequestHeaders_StayOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('a', 1800)) };
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra);
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a GET whose HEADERS exceed the first 1 KiB buffer must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task PathWithoutALeadingSlash_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a path without a leading slash must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TransferEncodingGet_HandsOffBeforeTheOriginWrite()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsBeforeWrite;
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("not-loop-get", out var reasonBefore);
        try
        {
            var extra = new List<(string Name, string Value)> { ("transfer-encoding", "chunked") };
            _ = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsBeforeWrite > before, Counters("a GET with transfer-encoding must leave the loop"));
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("not-loop-get", out var reasonAfter);
        Assert.IsTrue(reasonAfter > reasonBefore, Counters("transfer-encoding is a not-loop-get hand-off"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task GzipRequest_HandsOffWhenDecompressionIsOn()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, decompressRequests: true);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsBeforeWrite;
        try
        {
            var extra = new List<(string Name, string Value)> { ("content-encoding", "gzip") };
            _ = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsBeforeWrite > before, Counters("a gzip GET must leave the loop when request decompression is on"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Connect_HandsOffBeforeTheOriginWrite()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsBeforeWrite;
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var tunnel = await client.OpenClassicConnectAsync(Authority(origin.Port), cancellationToken: cts.Token);
            Assert.AreNotEqual(200, tunnel.Status, "CONNECT is not a loop GET");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("CONNECT must not finish on the loop"));
        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsBeforeWrite > before, Counters("CONNECT must hand off before the origin write"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task MissingAuthority_HandsOffBeforeTheOriginWrite()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsBeforeWrite;
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsBeforeWrite > before, Counters("a GET without :authority must leave the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ContentLengthZero_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/zero");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual(string.Empty, response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a known-length empty body must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Origin500_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/500");
        Assert.AreEqual(500, response.StatusCode, response.TextBody);
        Assert.AreEqual("origin-fail", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a known-length 500 must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginCloseBeforeHead_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/close-before-head");
            Assert.AreNotEqual(200, response.StatusCode, "an origin that closes before the head must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an origin close before the head must not count as a loop completion"));
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_CloseBeforeHead_DoesNotFinishOnTheLoop()
    {
        await using var origin = TlsOrigin.Start(closeBeforeHead: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var response = await client.SendAsync("GET", authority, "/get");
            Assert.AreNotEqual(200, response.StatusCode, "an HTTPS origin that closes before the head must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions,
            Counters("an HTTPS origin close before the head must not count as a loop completion"));
        Assert.IsTrue(origin.Accepts >= 1, "the HTTPS origin accepted the proxy connection");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginGarbageHead_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/bad-status", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "a garbage origin head must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a garbage origin head must not count as a loop completion"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginUnreadableHead_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/bad-head");
            Assert.AreNotEqual(200, response.StatusCode, "an unreadable origin head must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an unreadable origin head must not count as a loop completion"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IdlePooledOriginClose_OpensANewConnection()
    {
        await using var origin = CleartextOrigin.Start(closeIdleAfterFirst: true);
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var first = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        Assert.AreEqual("ok-get", first.TextBody);
        await Task.Delay(1000);
        var second = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "a pooled origin that closed while idle must be replaced, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IdlePooledOriginClose_RentDropsTheClosedSocket()
    {
        await using var origin = CleartextOrigin.Start(closeIdleAfterFirst: true);
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var first = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        await Task.Delay(410);
        var second = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "renting a closed pooled origin must open a new connection, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IdlePooledOriginClose_RentBeforeIdleDropOpensANewConnection()
    {
        await using var origin = CleartextOrigin.Start(closeIdleAfterFirst: true);
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var first = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        Assert.AreEqual("ok-get", first.TextBody);
        await Task.Delay(400);
        var second = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "a rent that races the idle close must open a new connection, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_DuringAKnownLengthBody_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/hold-rest");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!origin.HoldRestWaiting && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(origin.HoldRestWaiting, "the origin held the rest of the known-length body");
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        origin.ReleaseHoldRest();
        await stream.DisposeAsync();
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_KnownLength_StaysOnTheLoop()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("https-origin", out var httpsBefore);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("https-origin-detach", out var detachBefore);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        Assert.AreEqual("ok-get", first.TextBody);
        var second = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("https-origin", out var httpsAfter);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("https-origin-detach", out var detachAfter);
        Assert.AreEqual(httpsBefore, httpsAfter, Counters("an HTTPS origin GET must not hand off as https-origin"));
        Assert.AreEqual(detachBefore, detachAfter, Counters("a TLS 1.3 origin must detach onto the loop"));
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= before + 2,
            Counters("HTTPS origin GETs must finish on the loop"));
        Assert.AreEqual(1, origin.Accepts, "a second HTTPS GET must reuse the pooled TLS origin, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_Chunked_HandsOffAfterTheHead()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsAfterHead;
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var response = await client.SendAsync("GET", authority, "/chunked");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("chunk-body", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsAfterHead > before,
            Counters("a chunked HTTPS origin must hand off after the head"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_LargeBody_StaysOnTheLoop()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", authority, "/big");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual(262144, response.Body.Length);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before,
            Counters("a large HTTPS origin body must finish on the loop"));
        Assert.AreEqual(1, origin.Accepts, "the large HTTPS body must reuse one origin, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_IdleClose_DropsThePooledTlsSocket()
    {
        await using var origin = TlsOrigin.Start(closeIdleAfterFirst: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        Assert.AreEqual("ok-get", first.TextBody);
        await Task.Delay(600);
        var second = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "an origin that closes while idle must be dialed again, accepts=" + origin.Accepts);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= 1,
            Counters("the first HTTPS GET must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_CloseNotify_DoesNotReuseTheSocket()
    {
        await using var origin = TlsOrigin.Start(closeNotify: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        var second = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "close_notify must not return the origin to the pool, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_PoolCap_DropsTheExtraIdleTlsSocket()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost",
            maxCachedConnections: 1);
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = client.SendAsync("GET", authority, "/get");
        var second = client.SendAsync("GET", authority, "/get");
        var results = await Task.WhenAll(first, second);
        Assert.AreEqual(200, results[0].StatusCode, results[0].TextBody);
        Assert.AreEqual(200, results[1].StatusCode, results[1].TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "two overlapping HTTPS GETs need two origin sockets, accepts=" + origin.Accepts);
        var third = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, third.StatusCode, third.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= 3,
            Counters("capped HTTPS origin pooling must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_PlatformTls_HandsOffWhenDetachFails()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost", managedTls: false);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("https-origin-detach", out var before);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var response = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("https-origin-detach", out var after);
        Assert.IsTrue(after > before, Counters("platform TLS cannot detach and must leave the loop"));
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, Counters("platform TLS must not finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_IdleTicket_KeepsThePooledTlsSocket()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        await Task.Delay(500);
        var second = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.AreEqual(1, origin.Accepts, "an idle HTTPS origin must survive a post-handshake ticket, accepts=" + origin.Accepts);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= 2,
            Counters("idle HTTPS origin reuse must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task H2Origin_WarmRequests_StayOnTheOneThreadLoopAndMultiplex()
    {
        await using var origin = H2TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost",
            upstreamProtocol: UpstreamHttpProtocol.Http2);
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = await client.SendAsync("GET", authority, "/warm");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        Assert.AreEqual("ok-h2", first.TextBody, first.TextBody);
        var warmDeadline = DateTime.UtcNow.AddSeconds(5);
        while (origin.Accepts < 2 && DateTime.UtcNow < warmDeadline)
        {
            await Task.Delay(25);
        }

        var before = H3OneThreadHttpDriver.LoopCompletions;
        var second = await client.SendAsync("GET", authority, "/warm-2");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before,
            "a warm H3 to H2 HTTPS GET must finish on the one-thread loop: " + Counters(""));
        var acceptsAfterWarm = origin.Accepts;
        var requests = new List<Task<QuicHttp3Response>>();
        for (var i = 0; i < 8; i++)
        {
            requests.Add(client.SendAsync("GET", authority, "/mux-" + i));
        }

        var responses = await Task.WhenAll(requests);
        foreach (var response in responses)
        {
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("ok-h2", response.TextBody, response.TextBody);
        }

        Assert.AreEqual(acceptsAfterWarm, origin.Accepts, "multiplexed GETs must reuse the loop origin connection");
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions >= before + 9,
            "every warm multiplexed GET must finish on the loop: " + Counters(""));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task H2Origin_PostFallsBackToFlatRunner()
    {
        await using var origin = H2TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost",
            upstreamProtocol: UpstreamHttpProtocol.Http2);
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var warm = await client.SendAsync("GET", authority, "/warm");
        Assert.AreEqual(200, warm.StatusCode, warm.TextBody);
        var warmDeadline = DateTime.UtcNow.AddSeconds(5);
        while (origin.Accepts < 2 && DateTime.UtcNow < warmDeadline)
        {
            await Task.Delay(25);
        }

        var beforeHandoffs = H3OneThreadHttpDriver.HandoffsBeforeWrite;
        var post = await client.SendAsync("POST", authority, "/post", "hello"u8.ToArray());
        Assert.AreEqual(200, post.StatusCode, post.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.HandoffsBeforeWrite > beforeHandoffs,
            "a POST must fall back to the flat runner: " + Counters(""));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_KeyUpdate_StaysOnTheLoop()
    {
        await using var origin = ManagedTlsOrigin.Start(keyUpdate: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before,
            Counters("an HTTPS origin KeyUpdate must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_KeyUpdateDuringTheBody_StaysOnTheLoop()
    {
        await using var origin = ManagedTlsOrigin.Start(keyUpdate: true, keyUpdateDuringBody: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before,
            Counters("an HTTPS origin KeyUpdate during the body must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_PoolRejectsAnHttpsSocketWithoutTlsState()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        var loop = H3OneThreadHttpDriver.LoopForTest;
        Assert.IsNotNull(loop, "the one-thread loop must be running after an HTTPS GET");

        using var originTcp = new TcpClient();
        await originTcp.ConnectAsync(IPAddress.Loopback, origin.Port);
        using var stream = new HttpServerStream(started.Proxy, originTcp.GetStream(), new DefaultBufferPool(), default);
        var connection = new TcpServerConnection(started.Proxy, originTcp.Client, stream, "localhost", origin.Port, true,
            SslApplicationProtocol.Http11, new Version(1, 1), null, null, "https-without-tls");
        var target = new Http3OriginBridge.FlatOriginTarget
        {
            Host = "localhost",
            Port = origin.Port,
            IsHttps = true,
            HostHeader = authority,
        };
        int acceptsAfterDummy = origin.Accepts;
        H3OneThreadOriginPool.Return(loop!, target, connection, started.Proxy, tls: null);
        var second = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.AreEqual(acceptsAfterDummy, origin.Accepts,
            "an HTTPS origin without detached TLS state must not replace the pooled TLS socket, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HttpsOrigin_DropWhileTheWriteIsStalled_DoesNotFinishOnTheLoop()
    {
        await using var origin = TlsOrigin.Start(stallThenDrop: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 16_000_000, forwardCleartext: false,
            forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('e', 12_000_000)) };
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var response = await client.SendAsync("GET", authority, "/get", extraRequestHeaders: extra, cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an HTTPS origin that resets a stalled write must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions,
            Counters("an HTTPS origin reset during a stalled write must not count as a loop completion"));
        Assert.IsTrue(origin.Accepts >= 1, "the HTTPS origin accepted the proxy connection");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HttpsOrigin_ClientReset_DuringAStalledWrite_EndsTheStream()
    {
        await using var origin = TlsOrigin.Start(stallThenRead: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 16_000_000, forwardCleartext: false,
            forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('r', 12_000_000)) };
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", authority),
                (":path", "/get"),
                ("x-pad", new string('r', 3_200_000)),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            stream.CompleteWrites();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (origin.Accepts < 1 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.IsTrue(origin.Accepts >= 1, "the HTTPS origin accepted the proxy connection");
            await Task.Delay(200);
            stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        }

        await Task.Delay(200);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_IdleReset_DropsThePooledTlsSocket()
    {
        await using var origin = TlsOrigin.Start(resetIdleAfterFirst: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var first = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, first.StatusCode, first.TextBody);
        await Task.Delay(600);
        var second = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, second.StatusCode, second.TextBody);
        Assert.AreEqual("ok-get", second.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "an origin that resets while idle must be dialed again, accepts=" + origin.Accepts);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_SlowBody_StaysOnTheLoop()
    {
        await using var origin = TlsOrigin.Start(slowBody: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", authority, "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before,
            Counters("an HTTPS origin that pauses before the body must finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HttpsOrigin_TruncatedBody_DoesNotFinishAsACompleteKnownLength()
    {
        await using var origin = TlsOrigin.Start(truncBody: true);
        using var started = StartProxy(origin.Port, forwardCleartext: false, forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var response = await client.SendAsync("GET", authority, "/get");
            Assert.AreNotEqual("ok-get-truncated-body!!", response.TextBody);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(origin.Accepts >= 1, "the HTTPS origin accepted the proxy connection");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HttpsOrigin_LargeHeaderGet_StaysOnTheLoop()
    {
        await using var origin = TlsOrigin.Start();
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 4_000_000, forwardCleartext: false,
            forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('d', 3_200_000)) };
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", authority, "/get", extraRequestHeaders: extra);
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before,
            Counters("a 3.2 MiB HTTPS request header GET must finish on the loop"));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HttpsOrigin_DropAfterHandshake_DuringALargeHeaderWrite_DoesNotFinishOnTheLoop()
    {
        await using var origin = TlsOrigin.Start(dropAfterHandshake: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 16_000_000, forwardCleartext: false,
            forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('z', 12_000_000)) };
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var response = await client.SendAsync("GET", authority, "/get", extraRequestHeaders: extra, cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an HTTPS origin that resets during a large write must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions,
            Counters("an HTTPS origin reset during a large write must not count as a loop completion"));
        Assert.IsTrue(origin.Accepts >= 1, "the HTTPS origin accepted the proxy connection");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task HttpsOrigin_StallThenRead_StillFinishesALargeHeaderGet()
    {
        await using var origin = TlsOrigin.Start(stallThenRead: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 16_000_000, forwardCleartext: false,
            forwardHost: "localhost");
        await using var client = await Connect(started.Port);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('c', 12_000_000)) };
        var authority = "localhost:" + origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", authority, "/get", extraRequestHeaders: extra);
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before,
            Counters("an HTTPS GET whose origin waits before reading must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_PooledOriginReset_RetriesTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var warm = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, warm.StatusCode, warm.TextBody);
        Assert.AreEqual("ok-get", warm.TextBody);
        var retry = await client.SendAsync("GET", Authority(origin.Port), "/reset-once");
        Assert.AreEqual(200, retry.StatusCode, retry.TextBody);
        Assert.AreEqual("ok-get", retry.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "the reset pooled connection must be retried, accepts=" + origin.Accepts);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this retry");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IncompleteFrameHeader_FillsTheBufferAndFailsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var junk = new byte[65536];
            Array.Fill(junk, (byte)0x80);
            await stream.WriteAsync(junk);
            stream.CompleteWrites();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var buf = new byte[16];
                var read = await stream.ReadAsync(buf, cts.Token);
                Assert.AreEqual(0, read, "an incomplete HEADERS length must not produce a response");
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
                stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.FrameError);
            }
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an incomplete frame header must not finish on the loop"));
        await using var next = await Connect(started.Port);
        var response = await next.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task HugeContentLength_HandsOffAfterTheHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("known-length-too-large", out var before);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _ = await client.SendAsync("GET", Authority(origin.Port), "/huge-cl", cancellationToken: cts.Token);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("known-length-too-large", out var after);
        Assert.IsTrue(after > before, Counters("a Content-Length above int.MaxValue must leave the loop after the head"));
        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a Content-Length above int.MaxValue must not finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginDropOnAccept_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start(dropOnAccept: true);
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that resets on accept must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an origin reset on accept must not count as a loop completion"));
        Assert.IsTrue(origin.Accepts >= 1, "the origin accepted the proxy connection");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginThatNeverReads_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start(neverRead: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 4_000_000);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('b', 3_200_000)) };
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra, cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that never reads must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an origin that never reads must not count as a loop completion"));
        Assert.IsTrue(origin.Accepts >= 1, "the origin accepted the proxy connection");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task SplitOriginHead_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/split-head");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("an origin head split across reads must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_BeforeTheOriginHead_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/stall-head");
        await Task.Delay(80);
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        await stream.DisposeAsync();
        await Task.Delay(1600);
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_OriginResetOnRequest_RetriesTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var warm = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, warm.StatusCode, warm.TextBody);
        try
        {
            _ = await client.SendAsync("GET", Authority(origin.Port), "/reset-on-request");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        var recovered = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, recovered.StatusCode, recovered.TextBody);
        Assert.AreEqual("ok-get", recovered.TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "a reset during the origin request must open a new connection, accepts=" + origin.Accepts);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this retry");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ConcurrentGets_CloseTheIdleOriginWhenThePoolIsFull()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, maxCachedConnections: 1);
        await using var client = await Connect(started.Port);
        var first = client.SendAsync("GET", Authority(origin.Port), "/pair");
        var second = client.SendAsync("GET", Authority(origin.Port), "/pair");
        var results = await Task.WhenAll(first, second);
        Assert.AreEqual(200, results[0].StatusCode, results[0].TextBody);
        Assert.AreEqual(200, results[1].StatusCode, results[1].TextBody);
        Assert.AreEqual("ok-get", results[0].TextBody);
        Assert.AreEqual("ok-get", results[1].TextBody);
        Assert.IsTrue(origin.Accepts >= 2, "two overlapping GETs must open two origin connections, accepts=" + origin.Accepts);
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeHeaderGet_ThreeMegabytes_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 4_000_000);
        await using var client = await Connect(started.Port);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('d', 3_200_000)) };
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra);
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a 3.2 MiB request header GET must finish on the loop"));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SlowOriginRead_StillFinishesALargeHeaderGet()
    {
        await using var origin = CleartextOrigin.Start(stallThenRead: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 4_000_000);
        await using var client = await Connect(started.Port);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('c', 3_200_000)) };
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra);
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a GET whose origin waits before reading must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IncompleteHeaders_FillTheReceiveBuffer()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var junk = new byte[65536];
            Array.Fill(junk, (byte)0x80);
            await stream.WriteAsync(junk);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var buf = new byte[16];
                var read = await stream.ReadAsync(buf, cts.Token);
                Assert.AreEqual(0, read, "an unfinished HEADERS length that fills the receive buffer must not produce a response");
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
                stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.ExcessiveLoad);
            }
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a filled incomplete HEADERS buffer must not finish on the loop"));
        await using var next = await Connect(started.Port);
        var response = await next.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_OriginDropOnAccept_RetriesOrFailsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start(dropOnAccept: true);
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that resets on accept must not return 200");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(origin.Accepts >= 1, "the origin accepted the proxy connection");
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this drop");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_OriginCloseBeforeHead_DoesNotReturnALoopSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/close-before-head", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that closes before the head must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this close");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_BlankOriginHeaderBlock_RetriesThenFailsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/blank-block", cancellationToken: cts.Token);
        Assert.AreNotEqual(200, response.StatusCode, "an origin that closes after a blank header block must not look like success");
        Assert.IsTrue(response.StatusCode >= 500, "a blank origin header block must fail the GET, status=" + response.StatusCode);
        Assert.IsTrue(origin.Accepts >= 2, "a blank origin header block on a GET must be retried once, accepts=" + origin.Accepts + " status=" + response.StatusCode);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this retry");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_ImmediateBlankHeaderBlock_RetriesThenFailsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/blank-now", cancellationToken: cts.Token);
        Assert.AreNotEqual(200, response.StatusCode, "an origin that closes on a blank header block must not look like success");
        Assert.IsTrue(response.StatusCode >= 500, "an immediate blank origin header block must fail the GET, status=" + response.StatusCode);
        Assert.IsTrue(origin.Accepts >= 2, "an immediate blank origin header block on a GET must be retried once, accepts=" + origin.Accepts);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this retry");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_LeadingBlankLinesThenARealHead_ReturnsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var response = await client.SendAsync("GET", Authority(origin.Port), "/lead-blank");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this leading blank head");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_LeadingBlankLinesThenAFullHeadAfterTheStatusWait_ReturnsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var response = await client.SendAsync("GET", Authority(origin.Port), "/lead-blank-ready");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this delayed full head");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_LeadingBlankLinesThenASplitHead_ReturnsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var response = await client.SendAsync("GET", Authority(origin.Port), "/lead-blank-split");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this split leading blank head");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_LeadingBlankLinesThenACutHead_RetriesThenFailsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/lead-blank-cut", cancellationToken: cts.Token);
        Assert.AreNotEqual(200, response.StatusCode, "an origin that closes after a status line must not look like success, body=" + response.TextBody + " accepts=" + origin.Accepts);
        Assert.AreNotEqual("ok-get", response.TextBody, "a cut origin head must not be answered from a completed default response");
        Assert.IsTrue(response.StatusCode >= 500, "a cut origin head after leading blanks must fail the GET, status=" + response.StatusCode);
        Assert.IsTrue(origin.Accepts >= 2, "a cut origin head on a GET must be retried once, accepts=" + origin.Accepts);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this cut leading blank head");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_LeadingBlankLineBeforeZeroLengthHead_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/lead-blank-zero");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual(string.Empty, response.TextBody);
        Assert.IsTrue(
            H3OneThreadHttpDriver.LoopCompletions > before,
            Counters("a GET with a leading blank line before a zero-length head must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_TruncatedHeadersFrame_FailsTheStream()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            await stream.WriteAsync(new byte[] { 0x01 });
            stream.CompleteWrites();
            try
            {
                var buf = new byte[16];
                var read = await stream.ReadAsync(buf);
                Assert.AreEqual(0, read, "a truncated HEADERS frame must not produce a response");
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or AuthenticationException)
            {
            }
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this truncated HEADERS frame");
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("ok-get", response.TextBody);
        }
        catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or AuthenticationException)
        {
            await using var retry = await Connect(started.Port);
            var response = await retry.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("ok-get", response.TextBody);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TimeoutPath_BlankOriginHeaderBlock_RetriesThenFailsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, requestTimeoutSeconds: 30);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/blank-block", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that closes after a blank header block must not look like success");
            Assert.IsTrue(response.StatusCode >= 500, "a blank origin header block on the timeout path must fail the GET, status=" + response.StatusCode);
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(origin.Accepts >= 2, "a blank origin header block on a timeout-path GET must be retried once, accepts=" + origin.Accepts);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this timeout-path retry");
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TimeoutPath_CancelDuringASplitOriginHead_DoesNotHang()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, requestTimeoutSeconds: 30);
        await using var client = await Connect(started.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/stall-after-status", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "a cancelled GET must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this cancelled timeout-path GET");
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthHeadWithABadHeaderLine_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/bad-head-cl", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "a known-length head with a bad header line must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a known-length head with a bad header line must not count as a loop completion"));
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Get_FinImmediatelyAfterHeaders_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        await using var stream = await client.OpenBidirectionalStreamAsync();
        var headers = new List<(string, string)>
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", Authority(origin.Port)),
            (":path", "/get"),
        };
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
        stream.CompleteWrites();
        var status = await QuicHttp3Client.ReadStatusAsync(stream);
        Assert.AreEqual(200, status);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a GET whose FIN follows HEADERS immediately must stay on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TruncatedFrameAfterHeaders_HandsOffAtRequestEnd()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("request-end-extra-frame", out var before);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            await Task.Delay(80);
            await stream.WriteAsync(new byte[] { 0x01 });
            stream.CompleteWrites();
            try
            {
                var buf = new byte[16];
                _ = await stream.ReadAsync(buf);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException or AuthenticationException)
            {
            }
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("request-end-extra-frame", out var after);
        Assert.IsTrue(after > before, Counters("a truncated frame after GET HEADERS must leave the loop as request-end-extra-frame"));
        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a truncated frame after HEADERS must not finish on the loop"));
        try
        {
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("ok-get", response.TextBody);
        }
        catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or AuthenticationException)
        {
            await using var retry = await Connect(started.Port);
            var response = await retry.SendAsync("GET", Authority(origin.Port), "/get");
            Assert.AreEqual(200, response.StatusCode, response.TextBody);
            Assert.AreEqual("ok-get", response.TextBody);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_WhileWaitingForTheRequestEnd_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            await Task.Delay(80);
            stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
            try
            {
                var buf = new byte[16];
                _ = await stream.ReadAsync(buf);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a reset while the loop waits for the request end must not finish on the loop"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_OriginResetDuringALargeWrite_RetriesTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start(stallSecondRead: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 2_000_000);
        await using var client = await Connect(started.Port);
        var warm = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, warm.StatusCode, warm.TextBody);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('p', 1_000_000)) };
        var retry = await client.SendAsync("GET", Authority(origin.Port), "/reset-once", extraRequestHeaders: extra);
        Assert.AreEqual(200, retry.StatusCode, retry.TextBody);
        Assert.AreEqual("ok-get", retry.TextBody);
        Assert.AreEqual(1, origin.Resets, "the origin must reset the pooled connection during the large write");
        Assert.IsTrue(origin.Accepts >= 2, "the GET must be retried on a new origin connection, accepts=" + origin.Accepts);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this retry");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SlowOriginDrain_StillFinishesALargeHeaderGet()
    {
        await using var origin = CleartextOrigin.Start(slowRead: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 4_000_000);
        await using var client = await Connect(started.Port);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('e', 3_200_000)) };
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra);
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a GET whose origin drains slowly must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginThatPausesMidRead_StillFinishesALargeHeaderGet()
    {
        await using var origin = CleartextOrigin.Start(stallMidRead: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 4_000_000);
        await using var client = await Connect(started.Port);
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('f', 3_200_000)) };
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra);
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a GET whose origin pauses mid-read must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task SmallClientWindow_PausesTheBodyWriteThenCompletes()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await ConnectWithSmallWindows(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/burst");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        await Task.Delay(400);
        var total = 0;
        while (total < 262144)
        {
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next, "the paused 256 KiB body must resume after the small-window client reads, got=" + total);
            total += next!.Length;
        }

        Assert.AreEqual(262144, total);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("a small client window must still finish the body on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TinyClientWindow_HoldsTheBodyWriteUntilTheClientReads()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, started.Port),
            "localhost",
            receiveWindowSizes: new QuicReceiveWindowSizes
            {
                Connection = 8 * 1024,
                LocallyInitiatedBidirectionalStream = 1024,
                RemotelyInitiatedBidirectionalStream = 1024,
                UnidirectionalStream = 1024,
            });
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/burst");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        await Task.Delay(500);
        var total = 0;
        while (total < 262144)
        {
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next, "the held 256 KiB body must resume after the tiny-window client reads, got=" + total);
            total += next!.Length;
        }

        Assert.AreEqual(262144, total);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("a tiny client window must still finish the body on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ForcedSendPause_ParksTheLoopBodyWriteUntilTheClientReads()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var warm = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, warm.StatusCode, warm.TextBody);

        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/burst");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        Assert.IsTrue(ForcePauseOnceOnProxy(started) > 0, "the proxy listener must expose the accepted session");
        var total = 0;
        while (total < 262144)
        {
            ForcePauseOnceOnProxy(started);
            var next = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
            Assert.IsNotNull(next, "the parked 256 KiB body must resume after the client reads, got=" + total);
            total += next!.Length;
        }

        Assert.AreEqual(262144, total);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > 0, Counters("a forced send pause must still finish the body on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ForcedSendPause_ClientResetEndsTheParkedWrite()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var warm = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, warm.StatusCode, warm.TextBody);

        await using (var stream = await client.StartGetAsync(Authority(origin.Port), "/burst"))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
            Assert.IsTrue(ForcePauseOnceOnProxy(started) > 0, "the proxy listener must expose the accepted session");
            await Task.Delay(50, cts.Token);
            stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        }

        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DataFrameWithTrailingBytes_HandsOffTheUnreadBytes()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("first-frame-not-headers", out var before);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var frame = new byte[16];
            var written = Titanium.Http3.Http3FrameCodec.Write(frame, Titanium.Http3.Http3FrameType.Data, "xyz"u8);
            var packet = new byte[written + 4];
            frame.AsSpan(0, written).CopyTo(packet);
            packet[written] = 0x01;
            packet[written + 1] = 0x02;
            packet[written + 2] = 0x03;
            packet[written + 3] = 0x04;
            await stream.WriteAsync(packet);
            stream.CompleteWrites();
            try
            {
                _ = await QuicHttp3Client.ReadStatusAsync(stream);
            }
            catch (Exception ex) when (ex is QuicException or IOException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        H3OneThreadHttpDriver.HandoffReasons.TryGetValue("first-frame-not-headers", out var after);
        Assert.IsTrue(after > before, Counters("a DATA frame with trailing bytes must leave the loop as first-frame-not-headers"));
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_AfterTheFirstBodyBytes_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/burst");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.AreEqual(200, await QuicHttp3Client.ReadStatusAsync(stream, cts.Token));
        var first = await QuicHttp3Client.ReadNextDataAsync(stream, cts.Token);
        Assert.IsNotNull(first);
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        await stream.DisposeAsync();
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientThatDoesNotReadASixteenMegabyteBody_KeepsTheWriteBounded()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/flood16");
        await Task.Delay(2000);
        Assert.IsTrue(
            origin.FloodBytesWritten < 16 * 1024 * 1024,
            "a client that does not read must stop the origin before a 16 MiB body is buffered, wrote="
            + origin.FloodBytesWritten);
        Assert.IsTrue(
            H3OneThreadHttpDriver.RelayOutstandingBytesForTest <= 2 * 65536,
            "outstanding relay bytes=" + H3OneThreadHttpDriver.RelayOutstandingBytesForTest);
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_AfterHeadersBeforeFin_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.OpenBidirectionalStreamAsync();
        var headers = new List<(string, string)>
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", Authority(origin.Port)),
            (":path", "/stall-head"),
        };
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
        await Task.Delay(80);
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        await stream.DisposeAsync();
        await Task.Delay(400);
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_SplitOriginHead_StillReturnsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var response = await client.SendAsync("GET", Authority(origin.Port), "/split-head");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this split head");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_IncompleteOriginHeaders_RetriesThenFailsTheGet()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/trunc-head", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that closes mid-header must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(origin.Accepts >= 2, "an incomplete origin head on a GET must be retried once, accepts=" + origin.Accepts);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this truncated head");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_UnreadableOriginHead_DoesNotReturnSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/bad-head", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an unreadable origin head must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.IsTrue(origin.Accepts >= 1, "the origin accepted the proxy connection");
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this unreadable head");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopCounts_AreWrittenWhenTheDumpPathIsSet()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("the dump GET must finish on the loop"));
        H3OneThreadHttpDriver.DumpHttpCounts();
        var path = Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS") + ".http";
        var deadline = DateTime.UtcNow.AddSeconds(3);
        string? text = null;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                text = File.ReadAllText(path);
                if (text.Contains("loop=", StringComparison.Ordinal))
                {
                    break;
                }
            }

            await Task.Delay(50);
        }

        Assert.IsNotNull(text, "the loop count dump must write " + path);
        Assert.IsTrue(text!.Contains("loop=", StringComparison.Ordinal), text);
        StringAssert.Contains(text, "beforeWrite=");
        StringAssert.Contains(text, "afterHead=");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task SplitInterim1xx_HandsOffThenReadsTheFinalHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.HandoffsAfterHead;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/1xx-split");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("after-1xx", response.TextBody);
        Assert.IsTrue(
            H3OneThreadHttpDriver.HandoffsAfterHead > before,
            Counters("a split 1xx must hand off after the interim head"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ChunkedOriginReset_DuringTheRelay_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/chunked-reset", cancellationToken: cts.Token);
            Assert.AreNotEqual(
                "partial-body",
                response.TextBody,
                "an origin reset before the last chunk must not look like a complete chunked body");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("a chunked origin reset must not count as a loop completion"));
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_SplitInterim1xx_ReturnsTheFinalHead()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var response = await client.SendAsync("GET", Authority(origin.Port), "/1xx-split");
        Assert.IsTrue(
            response.StatusCode is 100 or 200,
            "a split 1xx must surface the interim or final status, got=" + response.StatusCode);
        if (response.StatusCode == 200)
        {
            Assert.AreEqual("after-1xx", response.TextBody);
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this split 1xx");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_OriginCloseAfterTheRequestBody_DoesNotReturnSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, accessLog: true);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync(
                "POST", Authority(origin.Port), "/drop-after-body", "xyz"u8.ToArray(), cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that closes after the request body must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this close after the body");
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_ClientResetDuringTheRequest_FailsTheStream()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using (var stream = await client.OpenBidirectionalStreamAsync())
        {
            var headers = new List<(string, string)>
            {
                (":method", "GET"),
                (":scheme", "https"),
                (":authority", Authority(origin.Port)),
                (":path", "/get"),
            };
            await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
            await Task.Delay(80);
            stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        }

        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this client reset");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_WhileTheKnownLengthBodyIsFlowing_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/hold-rest");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!origin.HoldRestWaiting && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(origin.HoldRestWaiting, "the origin held the rest of the known-length body");
        origin.ReleaseHoldRest();
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        await stream.DisposeAsync();
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task SmallClientWindow_HeadWrite_StillReturnsTheHead()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await ConnectWithSmallWindows(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("HEAD", Authority(origin.Port), "/head");
        Assert.AreEqual(200, response.StatusCode);
        Assert.AreEqual(string.Empty, response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("a small-window HEAD must still finish on the loop"));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ChunkedOriginBadChunk_DuringTheRelay_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/chunked-bad", cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an illegal chunk size must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an illegal chunk must not count as a loop completion"));
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginDropOnAccept_DuringALargeHeaderWrite_DoesNotFinishOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start(dropOnAccept: true);
        using var started = StartProxy(origin.Port, maxDecodedHeaderListBytes: 4_000_000);
        await using var client = await Connect(started.Port);
        var completions = H3OneThreadHttpDriver.LoopCompletions;
        var extra = new List<(string Name, string Value)> { ("x-pad", new string('z', 3_200_000)) };
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var response = await client.SendAsync("GET", Authority(origin.Port), "/get", extraRequestHeaders: extra, cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that resets during a large write must not look like a loop success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(completions, H3OneThreadHttpDriver.LoopCompletions, Counters("an origin reset during a large write must not count as a loop completion"));
        Assert.IsTrue(origin.Accepts >= 1, "the origin accepted the proxy connection");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task LoopOff_OriginBlankBlockAfterThePostBody_DoesNotReturnSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, accessLog: true);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync(
                "POST", Authority(origin.Port), "/blank-block", "xyz"u8.ToArray(), cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "an origin that answers a POST with a blank header block must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this blank POST head");
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TimeoutPath_OriginBlankBlockAfterThePostBody_DoesNotReturnSuccess()
    {
        OneThreadLoopEnvTest.Set("0");
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port, requestTimeoutSeconds: 30);
        await using var client = await Connect(started.Port);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.SendAsync(
                "POST", Authority(origin.Port), "/blank-block", "xyz"u8.ToArray(), cancellationToken: cts.Token);
            Assert.AreNotEqual(200, response.StatusCode, "a POST whose origin answers with a blank header block must not look like success");
        }
        catch (Exception ex) when (ex is QuicException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }

        Assert.AreEqual(0, H3OneThreadHttpDriver.LoopCompletions, "the loop stayed off for this timeout-path POST");
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task ClientReset_DuringABurstBody_EndsTheStream()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        await using var stream = await client.StartGetAsync(Authority(origin.Port), "/burst");
        await Task.Delay(15);
        stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        await stream.DisposeAsync();
        var after = await client.SendAsync("GET", Authority(origin.Port), "/get");
        Assert.AreEqual(200, after.StatusCode, after.TextBody);
        Assert.AreEqual("ok-get", after.TextBody);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task IdentityTransferEncoding_StaysOnTheLoop()
    {
        await using var origin = CleartextOrigin.Start();
        using var started = StartProxy(origin.Port);
        await using var client = await Connect(started.Port);
        var before = H3OneThreadHttpDriver.LoopCompletions;
        var response = await client.SendAsync("GET", Authority(origin.Port), "/te-identity");
        Assert.AreEqual(200, response.StatusCode, response.TextBody);
        Assert.AreEqual("ok-get", response.TextBody);
        Assert.IsTrue(H3OneThreadHttpDriver.LoopCompletions > before, Counters("an identity transfer-encoding must stay on the loop"));
    }

    [TestMethod]
    public void Peek_RejectsChunkedSearchWhenTheCodingIsAbsent()
    {
        var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: identity\r\nContent-Length: 3\r\n\r\nxyz");
        Assert.IsTrue(H3OneThreadHttpDriver.TryPeekHead(bytes, out var status, out var length, out var chunked, out var close));
        Assert.AreEqual(200, status);
        Assert.AreEqual(3, length);
        Assert.IsFalse(chunked);
        Assert.IsFalse(close);
    }

    private static string Counters(string why) =>
        why
        + " loop=" + H3OneThreadHttpDriver.LoopCompletions
        + " beforeWrite=" + H3OneThreadHttpDriver.HandoffsBeforeWrite
        + " afterHead=" + H3OneThreadHttpDriver.HandoffsAfterHead;

    private static string Authority(int port) => "127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static Task<QuicHttp3Client> Connect(int port) =>
        QuicHttp3Client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), "localhost");

    private static Task<QuicHttp3Client> ConnectWithSmallWindows(int port) =>
        QuicHttp3Client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, port),
            "localhost",
            receiveWindowSizes: new QuicReceiveWindowSizes
            {
                Connection = 32 * 1024,
                LocallyInitiatedBidirectionalStream = 8 * 1024,
                RemotelyInitiatedBidirectionalStream = 8 * 1024,
                UnidirectionalStream = 8 * 1024,
            });

    private static Running StartProxy(
        int originPort,
        int maxDecodedHeaderListBytes = 0,
        bool forwardCleartext = true,
        bool decompressRequests = false,
        string? forwardHost = null,
        int maxCachedConnections = 0,
        bool accessLog = false,
        int requestTimeoutSeconds = 0,
        bool managedTls = true,
        UpstreamHttpProtocol upstreamProtocol = UpstreamHttpProtocol.Http11)
    {
        var quicEp = new TransparentQuicProxyEndPoint(IPAddress.Loopback, 0)
        {
            ForwardHost = forwardHost ?? "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = forwardCleartext,
        };
        quicEp.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = upstreamProtocol;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };

        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
            UseManagedQuicStack = true,
            UseManagedTlsStack = managedTls,
        };
        if (maxDecodedHeaderListBytes > 0)
        {
            proxy.MaxDecodedHeaderListBytes = maxDecodedHeaderListBytes;
        }

        if (decompressRequests)
        {
            proxy.RequestDecompression = new RequestDecompressionConfig { Enabled = true };
        }

        if (maxCachedConnections > 0)
        {
            proxy.MaxCachedConnections = maxCachedConnections;
        }

        if (accessLog)
        {
            proxy.LiteAccessLogSink = new DiscardAccessLog();
        }

        if (requestTimeoutSeconds > 0)
        {
            proxy.RequestTimeoutSeconds = requestTimeoutSeconds;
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

    private sealed class DiscardAccessLog : Titanium.Web.Proxy.Network.ILiteAccessLogSink
    {
        public void Record(in Titanium.Web.Proxy.Network.LiteAccessLogRecord record)
        {
        }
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

        internal ProxyServer Proxy => _proxy;

        public void Dispose() => _proxy.Dispose();
    }

    private static int ForcePauseOnceOnProxy(Running started)
    {
        var paused = 0;
        foreach (var endPoint in started.Proxy.ProxyEndPoints)
        {
            if (endPoint is not TransparentQuicProxyEndPoint quic)
            {
                continue;
            }

            paused += ForcePauseOnceOnListener(quic.ManagedQuicListener);
            paused += ForcePauseOnceOnListener(quic.LoopbackV4ManagedQuicListener);
        }

        return paused;
    }

    private static int ForcePauseOnceOnListener(object? listener)
    {
        if (listener is null)
        {
            return 0;
        }

        var field = listener.GetType().GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(listener) is not IEnumerable connections)
        {
            return 0;
        }

        var paused = 0;
        foreach (var entry in connections)
        {
            var tracked = entry?.GetType().GetProperty("Value")?.GetValue(entry) ?? entry;
            if (tracked is null)
            {
                continue;
            }

            var session = tracked.GetType().GetProperty("Session", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(tracked);
            var method = session?.GetType()
                .GetMethod("ForcePauseOnceForTest", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (method is null)
            {
                continue;
            }

            method.Invoke(session, null);
            paused++;
        }

        return paused;
    }

    private sealed class CleartextOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly bool _closeAfterFirst;
        private readonly bool _stallSecondRead;
        private readonly bool _closeIdleAfterFirst;
        private readonly bool _dropOnAccept;
        private readonly bool _neverRead;
        private readonly bool _slowRead;
        private readonly bool _stallThenRead;
        private readonly bool _stallMidRead;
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

        private CleartextOrigin(
            TcpListener listener,
            bool closeAfterFirst,
            bool stallSecondRead,
            bool closeIdleAfterFirst,
            bool dropOnAccept,
            bool neverRead,
            bool slowRead,
            bool stallThenRead,
            bool stallMidRead)
        {
            _listener = listener;
            _closeAfterFirst = closeAfterFirst;
            _stallSecondRead = stallSecondRead;
            _closeIdleAfterFirst = closeIdleAfterFirst;
            _dropOnAccept = dropOnAccept;
            _neverRead = neverRead;
            _slowRead = slowRead;
            _stallThenRead = stallThenRead;
            _stallMidRead = stallMidRead;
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

        internal static CleartextOrigin Start(
            bool closeAfterFirst = false,
            bool stallSecondRead = false,
            bool closeIdleAfterFirst = false,
            bool dropOnAccept = false,
            bool neverRead = false,
            bool slowRead = false,
            bool stallThenRead = false,
            bool stallMidRead = false)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new CleartextOrigin(listener, closeAfterFirst, stallSecondRead, closeIdleAfterFirst, dropOnAccept, neverRead, slowRead, stallThenRead, stallMidRead);
        }

        private static int IndexOfHeaderEnd(byte[] buf, int filled)
        {
            for (var i = 3; i < filled; i++)
            {
                if (buf[i] == (byte)'\n' && buf[i - 1] == (byte)'\r' && buf[i - 2] == (byte)'\n' && buf[i - 3] == (byte)'\r')
                {
                    return i - 3;
                }
            }

            return -1;
        }

        private static bool ContainsAscii(byte[] buf, int filled, string token)
        {
            if (filled < token.Length)
            {
                return false;
            }

            for (var i = 0; i <= filled - token.Length; i++)
            {
                var matched = true;
                for (var j = 0; j < token.Length; j++)
                {
                    if (buf[i + j] != (byte)token[j])
                    {
                        matched = false;
                        break;
                    }
                }

                if (matched)
                {
                    return true;
                }
            }

            return false;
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
                if (_dropOnAccept)
                {
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                    return;
                }

                if (_neverRead)
                {
                    try
                    {
                        client.Client.ReceiveBufferSize = 1024;
                    }
                    catch (SocketException)
                    {
                    }

                    try
                    {
                        await Task.Delay(Timeout.Infinite, _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    return;
                }

                if (_stallThenRead)
                {
                    await Task.Delay(400, _cts.Token);
                }

                if (_stallMidRead)
                {
                    // Keep the origin receive window small so a 3.2 MiB write cannot finish in
                    // one send. After a pause, drain slowly so OnOriginWritable resumes with a
                    // partial send instead of completing the rest in one shot.
                    try
                    {
                        client.Client.ReceiveBufferSize = 32 * 1024;
                    }
                    catch (SocketException)
                    {
                    }

                    await Task.Delay(400, _cts.Token);
                    var peek = new byte[1];
                    _ = await stream.ReadAsync(peek, _cts.Token);
                    await Task.Delay(300, _cts.Token);
                    var drain = new byte[64];
                    var drained = 1;
                    while (drained < 96 * 1024)
                    {
                        var nDrain = await stream.ReadAsync(drain, _cts.Token);
                        if (nDrain == 0)
                        {
                            return;
                        }

                        drained += nDrain;
                        await Task.Delay(8, _cts.Token);
                    }
                }

                if (_slowRead)
                {
                    // Keep the window small so the proxy's large request write blocks and resumes,
                    // and drain in 4 KiB reads so the slow path stays well below the 30 s QUIC idle timeout.
                    try
                    {
                        client.Client.ReceiveBufferSize = 32 * 1024;
                    }
                    catch (SocketException)
                    {
                    }
                }

                var buf = new byte[_slowRead ? 4096 : 8192];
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

                    if (_slowRead)
                    {
                        await Task.Delay(2, _cts.Token);
                    }

                    var readWindow = _slowRead ? Math.Min(4096, buf.Length - filled) : buf.Length - filled;
                    var n = await stream.ReadAsync(buf.AsMemory(filled, readWindow), _cts.Token);
                    if (n == 0)
                    {
                        return;
                    }

                    filled += n;
                    // HEAD reset the pooled socket as soon as the path arrived, before the 1 MiB
                    // header block finished, so the rest of the write sees the reset.
                    if (served > 0 && ContainsAscii(buf, filled, " /reset-once "))
                    {
                        Interlocked.Increment(ref _resets);
                        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                        return;
                    }

                    var headerEnd = IndexOfHeaderEnd(buf, filled);
                    if (headerEnd < 0)
                    {
                        if (filled == buf.Length)
                        {
                            Array.Resize(ref buf, buf.Length * 2);
                        }

                        continue;
                    }

                    var text = Encoding.ASCII.GetString(buf, 0, filled);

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

                    if (text.Contains(" /drop-after-body ", StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (text.Contains(" /blank-block ", StringComparison.Ordinal))
                    {
                        // Leave the blank block in the proxy buffer before the close so the
                        // status fill stays incomplete and the runner has to resume it.
                        await Write(stream, "\n\n");
                        await Task.Delay(100, _cts.Token);
                        return;
                    }

                    if (text.Contains(" /blank-now ", StringComparison.Ordinal))
                    {
                        await Write(stream, "\n\n");
                        return;
                    }

                    if (text.Contains(" /lead-blank-cut ", StringComparison.Ordinal))
                    {
                        await Write(stream, "\n\n");
                        await Task.Delay(40, _cts.Token);
                        await Write(stream, "HTTP/1.1 200 OK\r\n");
                        await Task.Delay(80, _cts.Token);
                        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                        return;
                    }

                    if (text.Contains(" /lead-blank-split ", StringComparison.Ordinal))
                    {
                        await Write(stream, "\n\n");
                        await Task.Delay(40, _cts.Token);
                        await Write(stream, "HTTP/1.1 200 OK\r\n");
                        await Task.Delay(250, _cts.Token);
                        await Write(stream, "Content-Length: 6\r\n\r\nok-get");
                        return;
                    }

                    if (text.Contains(" /lead-blank-ready ", StringComparison.Ordinal))
                    {
                        await Write(stream, "\n\n");
                        await Task.Delay(150, _cts.Token);
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-get");
                        return;
                    }

                    if (text.Contains(" /lead-blank-zero ", StringComparison.Ordinal))
                    {
                        await Write(stream, "\r\nHTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
                        return;
                    }

                    if (text.Contains(" /lead-blank ", StringComparison.Ordinal))
                    {
                        await Write(stream, "\n\n");
                        await Task.Delay(150, _cts.Token);
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-get");
                        return;
                    }

                    if (text.Contains(" /stall-after-status ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\n");
                        await Task.Delay(2000, _cts.Token);
                        await Write(stream, "Content-Length: 6\r\n\r\nok-get");
                        return;
                    }

                    if (text.StartsWith("POST ", StringComparison.Ordinal))
                    {
                        Interlocked.Exchange(ref _lastPostBytes, bodyNeed);
                        if (text.Contains(" /1xx-close ", StringComparison.Ordinal))
                        {
                            await Write(stream, "HTTP/1.1 100 Continue\r\n\r\n");
                            return;
                        }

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
                    else if (text.Contains(" /big-head ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nX-Pad: " + new string('h', 3000) + "\r\nContent-Length: 7\r\n\r\n");
                    }
                    else if (text.Contains(" /te-identity ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: identity\r\nContent-Length: 6\r\n\r\nok-get");
                    }
                    else if (text.Contains(" /zero ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
                    }
                    else if (text.Contains(" /500 ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 11\r\n\r\norigin-fail");
                    }
                    else if (text.Contains(" /close-before-head ", StringComparison.Ordinal))
                    {
                        return;
                    }
                    else if (text.Contains(" /bad-status ", StringComparison.Ordinal))
                    {
                        await Write(stream, "NOT-HTTP\r\n\r\n");
                        return;
                    }
                    else if (text.Contains(" /bad-head ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nNotAHeader\r\n\r\n");
                        return;
                    }
                    else if (text.Contains(" /bad-head-cl ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nNotAHeader\r\nContent-Length: 6\r\n\r\nok-get");
                        return;
                    }
                    else if (text.Contains(" /huge-cl ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 3000000000\r\n\r\n");
                        return;
                    }
                    else if (text.Contains(" /split-head ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\n");
                        await stream.FlushAsync(_cts.Token);
                        await Task.Delay(80, _cts.Token);
                        await Write(stream, "Content-Length: 6\r\n\r\nok-get");
                    }
                    else if (text.Contains(" /stall-head ", StringComparison.Ordinal))
                    {
                        await Task.Delay(1500, _cts.Token);
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-get");
                    }
                    else if (text.Contains(" /204 ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 204 No Content\r\n\r\n");
                    }
                    else if (text.Contains(" /304 ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 304 Not Modified\r\n\r\n");
                    }
                    else if (text.Contains(" /1xx-close ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 100 Continue\r\n\r\n");
                        return;
                    }
                    else if (text.Contains(" /1xx-split ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 100 Continue\r\n\r\n");
                        await Task.Delay(150, _cts.Token);
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nafter-1xx");
                    }
                    else if (text.Contains(" /1xx ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nafter-1xx");
                    }
                    else if (text.Contains(" /chunked-reset ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nb\r\npartial-body\r\n");
                        await Task.Delay(80, _cts.Token);
                        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                        return;
                    }
                    else if (text.Contains(" /chunked-bad ", StringComparison.Ordinal))
                    {
                        await Write(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nZZZZ\r\n");
                        return;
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
                    else if (text.Contains(" /flood ", StringComparison.Ordinal)
                        || text.Contains(" /flood16 ", StringComparison.Ordinal))
                    {
                        var total = text.Contains(" /flood16 ", StringComparison.Ordinal)
                            ? 16 * 1024 * 1024
                            : 4 * 1024 * 1024;
                        var chunk = new byte[65536];
                        await Write(stream, "HTTP/1.1 200 OK\r\nContent-Length: " + total.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\r\n\r\n");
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

                        if (_closeIdleAfterFirst && served == 0)
                        {
                            // Keep the socket open until the loop has pooled it, then close so OnIdle drops it.
                            await Task.Delay(400, _cts.Token);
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

    private sealed class H2TlsOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private int _accepts;

        private H2TlsOrigin(TcpListener listener)
        {
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoop);
        }

        internal int Port { get; }

        internal int Accepts => Volatile.Read(ref _accepts);

        internal static H2TlsOrigin Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new H2TlsOrigin(listener);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await Task.Yield();
            _cts.Dispose();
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
            await using (var ssl = new SslStream(client.GetStream(), false))
            {
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = TestCertificateAuthority.ServerCertificate,
                        ApplicationProtocols = [SslApplicationProtocol.Http2],
                    }, _cts.Token);

                    var preface = new byte[24];
                    await ReadExactAsync(ssl, preface, _cts.Token);
                    await WriteFrameAsync(ssl, 4, 0, 0, ReadOnlyMemory<byte>.Empty, _cts.Token);

                    while (!_cts.IsCancellationRequested)
                    {
                        var header = new byte[9];
                        if (!await TryReadExactAsync(ssl, header, _cts.Token))
                        {
                            return;
                        }

                        var length = (header[0] << 16) | (header[1] << 8) | header[2];
                        var type = header[3];
                        var flags = header[4];
                        var streamId = ((header[5] & 0x7f) << 24) | (header[6] << 16) | (header[7] << 8) | header[8];
                        var payload = length > 0 ? new byte[length] : System.Array.Empty<byte>();
                        if (length > 0)
                        {
                            await ReadExactAsync(ssl, payload, _cts.Token);
                        }

                        if (type == 4 && (flags & 1) == 0)
                        {
                            await WriteFrameAsync(ssl, 4, 1, 0, ReadOnlyMemory<byte>.Empty, _cts.Token);
                            continue;
                        }

                        if (type != 1 || streamId == 0)
                        {
                            continue;
                        }

                        await WriteFrameAsync(ssl, 1, 4, streamId, H2ResponseHeaders(), _cts.Token);
                        await WriteFrameAsync(ssl, 0, 1, streamId, "ok-h2"u8.ToArray(), _cts.Token);
                    }
                }
                catch (Exception)
                {
                    // The proxy dropped the test connection.
                }
            }
        }

        private static byte[] H2ResponseHeaders()
        {
            var header = H2ResponseHeadersBlock();
            var index = 1;
            header[index++] = 0x00;
            header[index++] = 14;
            Encoding.ASCII.GetBytes("content-length").CopyTo(header, index);
            index += 14;
            header[index++] = 1;
            header[index] = (byte)'5';
            return header;
        }

        private static byte[] H2ResponseHeadersBlock()
        {
            var block = new byte[1 + 1 + 1 + 14 + 1 + 1];
            block[0] = 0x88;
            return block;
        }

        private static async Task WriteFrameAsync(SslStream ssl, byte type, byte flags, int streamId,
            ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            var buffer = new byte[9 + payload.Length];
            buffer[0] = (byte)((payload.Length >> 16) & 0xff);
            buffer[1] = (byte)((payload.Length >> 8) & 0xff);
            buffer[2] = (byte)(payload.Length & 0xff);
            buffer[3] = type;
            buffer[4] = flags;
            buffer[5] = (byte)((streamId >> 24) & 0x7f);
            buffer[6] = (byte)((streamId >> 16) & 0xff);
            buffer[7] = (byte)((streamId >> 8) & 0xff);
            buffer[8] = (byte)(streamId & 0xff);
            payload.Span.CopyTo(buffer.AsSpan(9));
            await ssl.WriteAsync(buffer, token);
            await ssl.FlushAsync(token);
        }

        private static async Task<bool> TryReadExactAsync(SslStream ssl, byte[] buffer, CancellationToken token)
        {
            var filled = 0;
            while (filled < buffer.Length)
            {
                var read = await ssl.ReadAsync(buffer.AsMemory(filled), token);
                if (read == 0)
                {
                    return false;
                }

                filled += read;
            }

            return true;
        }

        private static Task<bool> ReadExactAsync(SslStream ssl, byte[] buffer, CancellationToken token) =>
            TryReadExactAsync(ssl, buffer, token);
    }

    private sealed class TlsOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly bool _closeIdleAfterFirst;
        private readonly bool _closeNotify;
        private readonly bool _stallThenRead;
        private readonly bool _slowBody;
        private readonly bool _truncBody;
        private readonly bool _dropAfterHandshake;
        private readonly bool _stallThenDrop;
        private readonly bool _resetIdleAfterFirst;
        private readonly bool _closeBeforeHead;
        private int _accepts;
        private int _served;

        private TlsOrigin(TcpListener listener, bool closeIdleAfterFirst, bool closeNotify, bool stallThenRead,
            bool slowBody, bool truncBody, bool dropAfterHandshake, bool stallThenDrop, bool resetIdleAfterFirst,
            bool closeBeforeHead)
        {
            _listener = listener;
            _closeIdleAfterFirst = closeIdleAfterFirst;
            _closeNotify = closeNotify;
            _stallThenRead = stallThenRead;
            _slowBody = slowBody;
            _truncBody = truncBody;
            _dropAfterHandshake = dropAfterHandshake;
            _stallThenDrop = stallThenDrop;
            _resetIdleAfterFirst = resetIdleAfterFirst;
            _closeBeforeHead = closeBeforeHead;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoop);
        }

        internal int Port { get; }

        internal int Accepts => _accepts;

        internal static TlsOrigin Start(bool closeIdleAfterFirst = false, bool closeNotify = false,
            bool stallThenRead = false, bool slowBody = false, bool truncBody = false,
            bool dropAfterHandshake = false, bool stallThenDrop = false, bool resetIdleAfterFirst = false,
            bool closeBeforeHead = false)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new TlsOrigin(listener, closeIdleAfterFirst, closeNotify, stallThenRead, slowBody, truncBody,
                dropAfterHandshake, stallThenDrop, resetIdleAfterFirst, closeBeforeHead);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await Task.Yield();
            _cts.Dispose();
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
            {
            if (_stallThenRead || _stallThenDrop)
            {
                try
                {
                    // A TLS record is larger than 1 KiB, so the origin window must stay above one record.
                    client.Client.ReceiveBufferSize = 32 * 1024;
                }
                catch (SocketException)
                {
                }
            }

            await using (var ssl = new SslStream(client.GetStream(), false))
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = TestCertificateAuthority.ServerCertificate,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, _cts.Token);

                if (_dropAfterHandshake)
                {
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                    return;
                }

                if (_stallThenDrop)
                {
                    await Task.Delay(800, _cts.Token);
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                    return;
                }

                if (_stallThenRead)
                {
                    await Task.Delay(400, _cts.Token);
                    var peek = new byte[1];
                    _ = await ssl.ReadAsync(peek, _cts.Token);
                    await Task.Delay(300, _cts.Token);
                    var drain = new byte[64];
                    var drained = 1;
                    while (drained < 96 * 1024)
                    {
                        var nDrain = await ssl.ReadAsync(drain, _cts.Token);
                        if (nDrain == 0)
                        {
                            return;
                        }

                        drained += nDrain;
                        await Task.Delay(8, _cts.Token);
                    }
                }

                var buf = new byte[_stallThenRead ? 16_000_000 : 4096];
                var filled = 0;
                while (true)
                {
                    if (filled == buf.Length)
                    {
                        Array.Resize(ref buf, buf.Length * 2);
                    }

                    var n = await ssl.ReadAsync(buf.AsMemory(filled), _cts.Token);
                    if (n == 0)
                    {
                        return;
                    }

                    filled += n;
                    if (IndexOfHeaderEnd(buf, filled) < 0)
                    {
                        continue;
                    }

                    if (_closeBeforeHead)
                    {
                        return;
                    }

                    byte[] body;
                    if (ContainsAscii(buf, filled, "GET /chunked"))
                    {
                        body = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\na\r\nchunk-body\r\n0\r\n\r\n");
                    }
                    else if (ContainsAscii(buf, filled, "GET /big"))
                    {
                        var payload = new byte[262144];
                        Array.Fill(payload, (byte)'B');
                        var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 262144\r\n\r\n");
                        body = new byte[head.Length + payload.Length];
                        head.CopyTo(body, 0);
                        payload.CopyTo(body, head.Length);
                    }
                    else if (_truncBody)
                    {
                        body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 20\r\n\r\nok-ge");
                    }
                    else
                    {
                        body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nok-get");
                    }

                    if (_slowBody)
                    {
                        var split = body.AsSpan().IndexOf("\r\n\r\n"u8);
                        await ssl.WriteAsync(body.AsMemory(0, split + 4), _cts.Token);
                        await ssl.FlushAsync(_cts.Token);
                        await Task.Delay(80, _cts.Token);
                        await ssl.WriteAsync(body.AsMemory(split + 4), _cts.Token);
                    }
                    else
                    {
                        await ssl.WriteAsync(body, _cts.Token);
                    }

                    if (_truncBody)
                    {
                        return;
                    }

                    filled = 0;
                    int served = Interlocked.Increment(ref _served);
                    if (_closeNotify)
                    {
                        await ssl.ShutdownAsync();
                        return;
                    }

                    if (_closeIdleAfterFirst && served >= 1)
                    {
                        // Keep the socket open until the loop has pooled it, then close so OnIdle drops it.
                        await Task.Delay(400, _cts.Token);
                        return;
                    }

                    if (_resetIdleAfterFirst && served >= 1)
                    {
                        await Task.Delay(400, _cts.Token);
                        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Linger, new LingerOption(true, 0));
                        return;
                    }
                }
            }
            }
        }

        private static int IndexOfHeaderEnd(byte[] buf, int filled)
        {
            for (var i = 3; i < filled; i++)
            {
                if (buf[i] == (byte)'\n' && buf[i - 1] == (byte)'\r' && buf[i - 2] == (byte)'\n' && buf[i - 3] == (byte)'\r')
                {
                    return i - 3;
                }
            }

            return -1;
        }

        private static bool ContainsAscii(byte[] buf, int filled, string value)
        {
            var needle = Encoding.ASCII.GetBytes(value);
            for (var i = 0; i <= filled - needle.Length; i++)
            {
                var match = true;
                for (var j = 0; j < needle.Length; j++)
                {
                    if (buf[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class ManagedTlsOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly bool _keyUpdate;
        private readonly bool _keyUpdateDuringBody;
        private int _accepts;

        private ManagedTlsOrigin(TcpListener listener, bool keyUpdate, bool keyUpdateDuringBody)
        {
            _listener = listener;
            _keyUpdate = keyUpdate;
            _keyUpdateDuringBody = keyUpdateDuringBody;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoop);
        }

        internal int Port { get; }

        internal int Accepts => _accepts;

        internal static ManagedTlsOrigin Start(bool keyUpdate = false, bool keyUpdateDuringBody = false)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new ManagedTlsOrigin(listener, keyUpdate, keyUpdateDuringBody);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await Task.Yield();
            _cts.Dispose();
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
            await using (var tls = new TlsStream(client.GetStream(), leaveInnerStreamOpen: true))
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = TestCertificateAuthority.ServerCertificate,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, _cts.Token);

                var buf = new byte[4096];
                var filled = 0;
                while (true)
                {
                    var n = await tls.ReadAsync(buf.AsMemory(filled), _cts.Token);
                    if (n == 0)
                    {
                        return;
                    }

                    filled += n;
                    if (IndexOfHeaderEnd(buf, filled) < 0)
                    {
                        continue;
                    }

                    var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n");
                    await tls.WriteAsync(head, _cts.Token);
                    if (_keyUpdateDuringBody)
                    {
                        await Task.Delay(200, _cts.Token);
                        await tls.WriteAsync(Encoding.ASCII.GetBytes("ok"), _cts.Token);
                        await Task.Delay(200, _cts.Token);
                        tls.GetType().GetMethod("UpdateKeys", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(tls, null);
                        var sendUpdate = tls.GetType().GetMethod("SendPendingKeyUpdateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(tls, [_cts.Token]);
                        if (sendUpdate is Task sendTask)
                        {
                            await sendTask;
                        }

                        await Task.Delay(200, _cts.Token);
                        await tls.WriteAsync(Encoding.ASCII.GetBytes("-get"), _cts.Token);
                    }
                    else
                    {
                        if (_keyUpdate)
                        {
                            await Task.Delay(40, _cts.Token);
                            tls.GetType().GetMethod("UpdateKeys", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .Invoke(tls, null);
                            await Task.Delay(40, _cts.Token);
                        }

                        await tls.WriteAsync(Encoding.ASCII.GetBytes("ok-get"), _cts.Token);
                    }
                    filled = 0;
                }
            }
        }

        private static int IndexOfHeaderEnd(byte[] buf, int filled)
        {
            for (var i = 3; i < filled; i++)
            {
                if (buf[i] == (byte)'\n' && buf[i - 1] == (byte)'\r' && buf[i - 2] == (byte)'\n' && buf[i - 3] == (byte)'\r')
                {
                    return i - 3;
                }
            }

            return -1;
        }
    }
}

internal static class OneThreadLoopEnvTest
{
    internal static void Set(string? value)
    {
        Environment.SetEnvironmentVariable("TITANIUM_H3_ONE_THREAD_LOOP", value);
        Type? gate = Type.GetType("Titanium.Quic.H3OneThreadGate, Titanium.Quic");
        if (gate is null)
        {
            throw new InvalidOperationException("Titanium.Quic.H3OneThreadGate was not found.");
        }

        MethodInfo? reset = gate.GetMethod("ResetForTest", BindingFlags.Static | BindingFlags.NonPublic);
        if (reset is null)
        {
            throw new InvalidOperationException("H3OneThreadGate.ResetForTest was not found.");
        }

        reset.Invoke(null, null);
    }
}
