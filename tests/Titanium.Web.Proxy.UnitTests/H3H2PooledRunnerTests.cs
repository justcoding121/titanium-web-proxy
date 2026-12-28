#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;
using HpackDecoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     H3→H2 on the flat pooled runner: the request must route through the pooled
///     <see cref="H3FlatRequestRunner" /> path, return the origin response, fail in-flight
///     streams on GOAWAY, keep the runner pool bounded, and reset pooled objects between requests.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3H2PooledRunnerTests
{
    private const byte EndStream = 0x1;
    private const byte EndHeaders = 0x4;

    [TestMethod]
    public async Task H3ToH2_RoutesThroughFlatPooledPath_AndReturnsCorrectResponse()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/hello"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(1, completions, "the H3→H2 request must stay on the flat pooled path");
            Assert.AreEqual(0, handoffs, "the H3→H2 request must not hand off to the full path");
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual("pong", await ReadBodyAsync(response));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_SmallPostBody_ReachesOriginOnFlatPath()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var body = "h3-md5"u8.ToArray();
            var request = new MemoryStream();
            await WriteHeadersFrame(request, false,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/md5"),
                ("content-length", body.Length.ToString()));
            await request.WriteAsync(Frame(0x0, body));

            var exchangesBefore = H3SessionlessDispatch.Exchanges;
            var smallBodiesBefore = H3SessionlessDispatch.SmallBodies;
            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(1, completions, "the small POST must stay on the flat pooled path");
            Assert.AreEqual(0, handoffs, "the small POST must not hand off to the full path");
            Assert.AreEqual(exchangesBefore + 1, H3SessionlessDispatch.Exchanges,
                "the small POST must count as one sessionless exchange");
            Assert.AreEqual(smallBodiesBefore + 1, H3SessionlessDispatch.SmallBodies,
                "the small POST must count as one small body");
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual(1, peer.Bodies.Count, "the origin must receive the request body");
            CollectionAssert.AreEqual(body, peer.Bodies[0], "the origin must receive the exact POST body");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_LargePostBody_IsHandedOffNotDropped()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var body = new byte[H3SessionlessDispatch.MaxSmallBodyBytes + 1];
            for (var i = 0; i < body.Length; i++)
                body[i] = (byte)(i & 0xff);
            var request = new MemoryStream();
            await WriteHeadersFrame(request, false,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/large"),
                ("content-length", body.Length.ToString()));
            await request.WriteAsync(Frame(0x0, body));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions, "a body over the small-body cap must not be claimed by the flat path");
            Assert.AreEqual(1, handoffs, "a body over the small-body cap must be handed off to the session path");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_GoAway_FailsCorrectInFlightStreams()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.GoAwayAfterHeaders);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            // A POST is not replayable after the request was written, so a GOAWAY that arrives
            // after the request HEADERS must fail the in-flight stream rather than retry.
            var request = new MemoryStream();
            await WriteHeadersFrame(request, false,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/goaway"),
                ("content-length", "4"));
            await request.WriteAsync(Frame(0x0, "body"u8.ToArray()));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions, "a GOAWAY must not complete the in-flight stream");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(0, await ReadStatusAsync(response), "no 200 response may be written after GOAWAY");
            Assert.IsTrue(peer.RequestCount >= 1, "the origin must have received the in-flight request");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task Pool_IsBounded_UnderSustainedLoad()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        const int workers = 8;
        const int perWorker = 25;
        var tasks = new Task[workers];
        for (var w = 0; w < workers; w++)
        {
            var worker = w;
            tasks[worker] = Task.Run(async () =>
            {
                var connection = Connection(proxy, peer.Port, out var cts);
                try
                {
                    for (var i = 0; i < perWorker; i++)
                    {
                        var request = new MemoryStream();
                        await WriteHeadersFrame(request, true,
                            (":method", "GET"),
                            (":scheme", "http"),
                            (":authority", $"127.0.0.1:{peer.Port}"),
                            (":path", $"/load/{worker}/{i}"));

                        var (response, completions, _) = await DispatchAsync(connection, request.ToArray(), cts.Token);
                        Assert.IsTrue(completions >= 1, "each request must complete on the flat pooled path");
                        Assert.AreEqual(200, await ReadStatusAsync(response));
                    }
                }
                finally
                {
                    cts.Dispose();
                }
            });
        }

        await Task.WhenAll(tasks);

        Assert.IsTrue(H3FlatRequestRunner.Pooled <= H3FlatRequestRunner.PoolCapacity,
            $"pooled runners {H3FlatRequestRunner.Pooled} must not exceed the cap {H3FlatRequestRunner.PoolCapacity}");
        Assert.IsTrue(H3FlatRequestRunner.Created <= H3FlatRequestRunner.PoolCapacity,
            $"created runners {H3FlatRequestRunner.Created} must not exceed the cap {H3FlatRequestRunner.PoolCapacity}");
    }

    [TestMethod]
    public async Task PooledObjects_AreReset_BetweenRequests()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var reusesBefore = H3FlatRequestRunner.RequestReuses;
            var count = H3FlatRequestRunner.PoolCapacity + 1;
            for (var i = 0; i < count; i++)
            {
                var request = new MemoryStream();
                await WriteHeadersFrame(request, true,
                    (":method", "GET"),
                    (":scheme", "http"),
                    (":authority", $"127.0.0.1:{peer.Port}"),
                    (":path", $"/pooled-{i}"),
                    ($"x-only-{i}", "own"));
                var (response, completions, _) = await DispatchAsync(connection, request.ToArray(), cts.Token);
                Assert.AreEqual(1, completions);
                Assert.AreEqual(200, await ReadStatusAsync(response));
            }

            Assert.IsTrue(H3FlatRequestRunner.RequestReuses > reusesBefore,
                "pooled runners must reuse their Request instance across requests");

            var requests = peer.Requests;
            Assert.AreEqual(count, requests.Count, "every request must reach the origin");
            for (var i = 0; i < count; i++)
            {
                var headers = requests[i];
                var own = headers.FindAll(h => h.Name.StartsWith("x-only-", StringComparison.Ordinal));
                Assert.AreEqual(1, own.Count,
                    $"request {i} must carry exactly one x-only-* header");
                Assert.AreEqual($"x-only-{i}", own[0].Name,
                    $"request {i} must carry its own x-only-* header");
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_GoAway_ReturnsSessionCtsExactlyOnce()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.GoAwayAfterHeaders);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, false,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/goaway-cts"),
                ("content-length", "4"));
            await request.WriteAsync(Frame(0x0, "body"u8.ToArray()));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(1, proxy.SessionCtsReturnCountForTest,
                "the GOAWAY-failed stream must return its session CTS exactly once");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_NormalRelease_ReusesPooledSessionCts()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var first = await CaptureSessionCtsAsync(connection, peer, cts.Token, "/reuse-cts-1");
            var second = await CaptureSessionCtsAsync(connection, peer, cts.Token, "/reuse-cts-2");

            Assert.IsNotNull(first, "the first H2 request must own a rented session CTS");
            Assert.AreSame(first, second,
                "a normal H2 release must return the session CTS to the pool for the next request");
            Assert.AreEqual(2, proxy.SessionCtsReturnCountForTest,
                "both normal H2 releases must return their session CTS exactly once");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_ClientCancellation_PropagatesToRentedSessionToken()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.HoldOpen);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var connectionCts);
        using var clientCts = new CancellationTokenSource();
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/cancel-h2-cts"));

            var sink = new MemoryStream();
            await sink.WriteAsync(request.ToArray());
            sink.Position = 0;
            var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(stream, clientCts.Token);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (peer.RequestCount == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.IsTrue(peer.RequestCount >= 1, "the origin must receive the H2 request before cancellation");

            var runner = H3FlatRequestRunner.LastStartedForTest;
            Assert.IsNotNull(runner, "the flat runner must be active while the H2 request is in flight");
            var sessionCts = GetRunnerSessionCts(runner!);
            Assert.IsNotNull(sessionCts, "the runner must hold a rented session CTS for the in-flight H2 request");

            clientCts.Cancel();
            Assert.IsTrue(sessionCts!.IsCancellationRequested,
                "client cancellation must cancel the rented session CTS");

            await connection.DrainBackgroundForTest();

            Assert.AreEqual(0, H3FlatRequestRunner.Completions - completions,
                "a client-cancelled H2 request must fail rather than complete");
            Assert.IsTrue(stream.IsDisposedForTest, "the cancelled client stream must be released");
            Assert.AreEqual(1, proxy.SessionCtsReturnCountForTest,
                "the abnormal cancellation path must return the session CTS exactly once");
        }
        finally
        {
            connectionCts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_ConnectionTeardown_ReturnsSessionCtsExactlyOnce()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.HoldOpen);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/teardown-cts"));

            var sink = new MemoryStream();
            await sink.WriteAsync(request.ToArray());
            sink.Position = 0;
            var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
            connection.DispatchForTest(stream, cts.Token);

            // Wait until the in-flight stream has registered its session CTS on the connection.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (connection.ActiveStreamCountForTest == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.AreEqual(1, connection.ActiveStreamCountForTest,
                "the in-flight stream must be registered before the teardown sweep runs");

            // Connection teardown sweep: FinalizeAllStreamsAsync must win the FinalizedFlag CAS
            // and return the session CTS exactly once.
            await connection.FinalizeAllStreamsForTest();
            await connection.DrainBackgroundForTest();

            Assert.AreEqual(1, proxy.SessionCtsReturnCountForTest,
                "the connection-teardown sweep must return the in-flight stream's session CTS exactly once");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_ForwardFailure_ReturnsRentedBodyAndQpack()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var pool = new CountingBufferPool();
        proxy.BufferPool = pool;
        var connection = Connection(proxy, peer.Port, out var cts);
        H3H2FastForward? captured = null;
        byte[]? rentedBody = null;
        H3FlatRequestRunner.AfterForwardForTest = fwd =>
        {
            captured = fwd;
            rentedBody = pool.GetBuffer();
            fwd.PreencodedBody = rentedBody;
            fwd.PreencodedBodyLength = 4;
            fwd.PreencodedBodyRented = true;
            fwd.PreencodedQpackHeaders = System.Buffers.ArrayPool<byte>.Shared.Rent(16);
            fwd.PreencodedQpackLength = 4;
            fwd.PreencodedQpackRented = true;
            throw new InvalidOperationException("simulated forward failure");
        };
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/forward-fail"));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
            Assert.IsNotNull(captured);
            Assert.IsFalse(captured!.PreencodedBodyRented, "the rented body must be returned on forward failure");
            Assert.IsNull(captured.PreencodedBody);
            Assert.IsFalse(captured.PreencodedQpackRented, "the rented QPACK block must be returned on forward failure");
            Assert.IsNull(captured.PreencodedQpackHeaders);
            Assert.IsNotNull(rentedBody);
            Assert.AreEqual(1, pool.ReturnCountFor(rentedBody!),
                "the rented body must be returned to the buffer pool exactly once");
        }
        finally
        {
            H3FlatRequestRunner.AfterForwardForTest = null;
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_ForwardFailure_ReleasesOriginStream()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        H3H2FastForward? captured = null;
        var lateTrailerCalls = 0;
        H3FlatRequestRunner.AfterForwardForTest = fwd =>
        {
            captured = fwd;
            fwd.TrailersAfterBody = _ =>
            {
                Interlocked.Increment(ref lateTrailerCalls);
                return Task.FromResult<byte[]?>(null);
            };
            throw new InvalidOperationException("simulated forward failure");
        };
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/forward-fail-trailers"));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
            Assert.IsNotNull(captured);
            Assert.AreEqual(1, lateTrailerCalls,
                "the late-trailers callback must run exactly once on forward failure");
            Assert.IsNull(captured!.TrailersAfterBody,
                "the late-trailers callback must be cleared after it runs");
        }
        finally
        {
            H3FlatRequestRunner.AfterForwardForTest = null;
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_MalformedSmallPostBody_FailsStream()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var cases = new (string Name, byte[] Request)[]
            {
                ("empty-data-then-eof", await SmallPostWithExtraAsync(Frame(0x0, Array.Empty<byte>()))),
                ("trailers-before-body", await SmallPostWithExtraAsync(Frame(0x1, Array.Empty<byte>()))),
                ("unexpected-frame", await SmallPostWithExtraAsync(Frame(0x3, Array.Empty<byte>()))),
                ("data-exceeds-length", await SmallPostWithExtraAsync(Frame(0x0, new byte[5]))),
                ("data-header-without-payload", await SmallPostWithExtraAsync(FrameHeader(0x0, 4))),
                ("data-after-length", await SmallPostWithExtraAsync(
                    Concat(Frame(0x0, "body"u8.ToArray()), Frame(0x0, new byte[1])))),
            };

            foreach (var (name, request) in cases)
            {
                var (response, completions, handoffs, stream) = await DispatchRawAsync(connection, request, cts.Token);
                Assert.AreEqual(0, completions, $"{name}: a malformed small body must not complete");
                Assert.AreEqual(0, handoffs, $"{name}: a malformed small body must stay on the flat path");
                Assert.AreEqual(0, await ReadStatusAsync(response), $"{name}: no response may be written");
                Assert.IsTrue(stream.IsDisposedForTest, $"{name}: the client stream must be released on failure");
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_SmallPostBodyWithTrailers_ReachesOrigin()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var body = "body"u8.ToArray();
            var request = new MemoryStream();
            await WriteHeadersFrame(request, false,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/trailers"),
                ("content-length", body.Length.ToString()));
            await request.WriteAsync(Frame(0x0, body));
            await request.WriteAsync(Frame(0x1, Array.Empty<byte>()));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(1, completions, "a small POST with trailing HEADERS must complete on the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual(1, peer.Bodies.Count);
            CollectionAssert.AreEqual(body, peer.Bodies[0]);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_BracketedAuthority_ForwardsToOrigin()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"[::1]:{peer.Port}"),
                (":path", "/bracketed"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(1, completions, "a bracketed authority must still route through the flat path");
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual(1, peer.RequestCount, "the origin must receive the bracketed-authority request");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_InterimResponse_IsForwardedBeforeFinalResponse()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.InterimThenOk);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/interim"));

            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(1, completions);
            Assert.AreEqual(0, handoffs);
            var statuses = await ReadStatusesAsync(response);
            CollectionAssert.AreEqual(new[] { 103, 200 }, statuses,
                "the interim 103 must be forwarded before the final 200");
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_ForwardFailure_LateTrailerThrowIsSwallowed()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        var lateTrailerCalls = 0;
        H3FlatRequestRunner.AfterForwardForTest = fwd =>
        {
            fwd.TrailersAfterBody = _ =>
            {
                Interlocked.Increment(ref lateTrailerCalls);
                throw new InvalidOperationException("simulated late trailer failure");
            };
            throw new InvalidOperationException("simulated forward failure");
        };
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/late-trailer-throw"));

            var (_, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), cts.Token);

            Assert.AreEqual(0, completions);
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(1, lateTrailerCalls,
                "the late-trailers callback must run once even when it throws");
        }
        finally
        {
            H3FlatRequestRunner.AfterForwardForTest = null;
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_AsyncSmallBodyRead_CompletesOnContinuation()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var body = "async-body"u8.ToArray();
            var headers = new MemoryStream();
            await WriteHeadersFrame(headers, false,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/async-body"),
                ("content-length", body.Length.ToString()));
            var first = Concat(headers.ToArray(), FrameHeader(0x0, (ulong)body.Length));
            var gated = new GatedStream(first, body);
            var stream = new Http3QuicStream(gated, requiresExplicitFlush: false, atReadEnd: false);
            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(stream, cts.Token);

            gated.Release();
            await connection.DrainBackgroundForTest();

            Assert.AreEqual(1, H3FlatRequestRunner.Completions - completions,
                "the async small-body read must complete on the continuation path");
            Assert.AreEqual(1, peer.Bodies.Count);
            CollectionAssert.AreEqual(body, peer.Bodies[0]);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    public async Task H3ToH2_AsyncSmallBodyRead_Cancelled_FailsStream()
    {
        await using var peer = await H2Peer.Start(H2Peer.Mode.Ok);
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, peer.Port, out var cts);
        try
        {
            var body = "async-body"u8.ToArray();
            var headers = new MemoryStream();
            await WriteHeadersFrame(headers, false,
                (":method", "POST"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", "/async-cancel"),
                ("content-length", body.Length.ToString()));
            var first = Concat(headers.ToArray(), FrameHeader(0x0, (ulong)body.Length));
            var gated = new GatedStream(first, body);
            var stream = new Http3QuicStream(gated, requiresExplicitFlush: false, atReadEnd: false);
            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(stream, cts.Token);

            cts.Cancel();
            await connection.DrainBackgroundForTest();

            Assert.AreEqual(0, H3FlatRequestRunner.Completions - completions,
                "a cancelled small-body read must fail the stream, not complete it");
            Assert.IsTrue(stream.IsDisposedForTest, "the client stream must be released on cancellation");
        }
        finally
        {
            cts.Dispose();
        }
    }

    private static async Task<CancellationTokenSource?> CaptureSessionCtsAsync(
        Http3Connection connection, H2Peer peer, CancellationToken token, string path)
    {
        CancellationTokenSource? captured = null;
        H3FlatRequestRunner.AfterForwardForTest = _ =>
        {
            var runner = H3FlatRequestRunner.LastStartedForTest;
            captured = runner is null ? null : GetRunnerSessionCts(runner);
        };
        try
        {
            var request = new MemoryStream();
            await WriteHeadersFrame(request, true,
                (":method", "GET"),
                (":scheme", "http"),
                (":authority", $"127.0.0.1:{peer.Port}"),
                (":path", path));
            var (response, completions, handoffs) = await DispatchAsync(connection, request.ToArray(), token);
            Assert.AreEqual(1, completions);
            Assert.AreEqual(0, handoffs);
            Assert.AreEqual(200, await ReadStatusAsync(response));
        }
        finally
        {
            H3FlatRequestRunner.AfterForwardForTest = null;
        }

        return captured;
    }

    private static CancellationTokenSource? GetRunnerSessionCts(H3FlatRequestRunner runner)
    {
        var field = typeof(H3FlatRequestRunner).GetField("_h2Cts",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return field?.GetValue(runner) as CancellationTokenSource;
    }

    private static async Task<byte[]> SmallPostWithExtraAsync(byte[] extra)
    {
        var request = new MemoryStream();
        await WriteHeadersFrame(request, false,
            (":method", "POST"),
            (":scheme", "http"),
            (":authority", "127.0.0.1:1"),
            (":path", "/malformed"),
            ("content-length", "4"));
        await request.WriteAsync(extra);
        return request.ToArray();
    }

    private static byte[] FrameHeader(ulong type, ulong length)
    {
        var prefix = new byte[16];
        var n = Http3VarInt.Write(prefix, type);
        n += Http3VarInt.Write(prefix.AsSpan(n), length);
        return prefix.AsSpan(0, n).ToArray();
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var part in parts)
            total += part.Length;
        var result = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }

    private static async Task<(byte[] Response, long Completions, long Handoffs, Http3QuicStream Stream)> DispatchRawAsync(
        Http3Connection connection, byte[] request, CancellationToken token)
    {
        var sink = new MemoryStream();
        await sink.WriteAsync(request);
        sink.Position = 0;
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
        var completions = H3FlatRequestRunner.Completions;
        var handoffs = H3FlatRequestRunner.Handoffs;
        connection.DispatchForTest(stream, token);
        await connection.DrainBackgroundForTest();
        var all = sink.ToArray();
        var response = all.Length > request.Length ? all.AsSpan(request.Length).ToArray() : Array.Empty<byte>();
        return (response, H3FlatRequestRunner.Completions - completions, H3FlatRequestRunner.Handoffs - handoffs, stream);
    }

    private static async Task<List<int>> ReadStatusesAsync(byte[] response)
    {
        var statuses = new List<int>();
        using var stream = new MemoryStream(response);
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
            if (frame is null)
                break;
            try
            {
                if (frame.Type == Titanium.Http3.Http3FrameType.Headers)
                {
                    var decoded = QpackDecoder.Decode(frame.Payload.Span);
                    foreach (var (name, value) in decoded)
                    {
                        if (name == ":status" && int.TryParse(value, out var status))
                            statuses.Add(status);
                    }
                }
            }
            finally
            {
                frame.ReturnPayload();
            }
        }
        return statuses;
    }

    private static async Task<string> ReadBodyAsync(byte[] response)
    {
        using var stream = new MemoryStream(response);
        var body = new MemoryStream();
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
            if (frame is null)
                break;
            try
            {
                if (frame.Type == Titanium.Http3.Http3FrameType.Data)
                    body.Write(frame.Payload.Span);
            }
            finally
            {
                frame.ReturnPayload();
            }
        }

        return Encoding.UTF8.GetString(body.ToArray());
    }

    private static async Task<(byte[] Response, long Completions, long Handoffs)> DispatchAsync(
        Http3Connection connection, byte[] request, CancellationToken token)
    {
        var sink = new MemoryStream();
        await sink.WriteAsync(request);
        sink.Position = 0;
        var stream = new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true);
        var completions = H3FlatRequestRunner.Completions;
        var handoffs = H3FlatRequestRunner.Handoffs;
        connection.DispatchForTest(stream, token);
        await connection.DrainBackgroundForTest();
        var all = sink.ToArray();
        var response = all.Length > request.Length ? all.AsSpan(request.Length).ToArray() : Array.Empty<byte>();
        return (response, H3FlatRequestRunner.Completions - completions, H3FlatRequestRunner.Handoffs - handoffs);
    }

    private static async Task<int> ReadStatusAsync(byte[] response)
    {
        using var stream = new MemoryStream(response);
        var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
        if (frame is null || frame.Type != Titanium.Http3.Http3FrameType.Headers)
            return 0;
        var decoded = QpackDecoder.Decode(frame.Payload.Span);
        frame.ReturnPayload();
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var status))
                return status;
        }

        return 0;
    }

    private static async Task WriteHeadersFrame(Stream stream, bool endStream,
        params (string Name, string Value)[] fields)
    {
        var block = QpackEncoder.Encode(new List<(string, string)>(fields));
        await Http3Frame.WriteAsync(stream, Titanium.Http3.Http3FrameType.Headers, block, CancellationToken.None,
            completeWrites: endStream);
    }

    private static byte[] Frame(ulong type, byte[] payload)
    {
        var prefix = new byte[16];
        var n = Http3VarInt.Write(prefix, type);
        n += Http3VarInt.Write(prefix.AsSpan(n), (ulong)payload.Length);
        var framed = new byte[n + payload.Length];
        prefix.AsSpan(0, n).CopyTo(framed);
        payload.CopyTo(framed.AsSpan(n));
        return framed;
    }

    private static Http3Connection Connection(ProxyServer proxy, int port, out CancellationTokenSource cts)
    {
        cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardCleartext = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = port,
        };
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", port,
            new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.Loopback, 9));
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
        var client = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        return Http3Connection.CreateForTest(
            new LoopbackConnection(), ep, auth, proxy, NullLogger.Instance, cts.Token, client);
    }

    private sealed class GatedStream : Stream
    {
        private readonly byte[] _first;
        private readonly byte[] _second;
        private readonly TaskCompletionSource<int> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _firstOffset;
        private int _secondOffset;
        private bool _firstDone;

        internal GatedStream(byte[] first, byte[] second)
        {
            _first = first;
            _second = second;
        }

        internal MemoryStream Response { get; } = new();

        internal void Release() => _gate.TrySetResult(_second.Length);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Response.Write(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_firstDone)
            {
                var take = Math.Min(buffer.Length, _first.Length - _firstOffset);
                _first.AsSpan(_firstOffset, take).CopyTo(buffer.Span);
                _firstOffset += take;
                if (_firstOffset >= _first.Length)
                    _firstDone = true;
                return new ValueTask<int>(take);
            }

            if (_secondOffset < _second.Length)
                return new ValueTask<int>(WaitSecondAsync(buffer, cancellationToken));

            return new ValueTask<int>(0);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Response.Write(buffer.Span);
            return default;
        }

        private async Task<int> WaitSecondAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var available = await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var take = Math.Min(buffer.Length, available);
            _second.AsSpan(_secondOffset, take).CopyTo(buffer.Span);
            _secondOffset += take;
            return take;
        }
    }

    private sealed class CountingBufferPool : IBufferPool
    {
        private readonly ConcurrentDictionary<byte[], int> _returns = new();

        public int BufferSize => 8192;

        public byte[] GetBuffer() => new byte[BufferSize];

        public byte[] GetBuffer(int bufferSize) => new byte[bufferSize];

        public void ReturnBuffer(byte[] buffer) =>
            _returns.AddOrUpdate(buffer, 1, static (_, count) => count + 1);

        public int ReturnCountFor(byte[] buffer) => _returns.TryGetValue(buffer, out var count) ? count : 0;

        public void Dispose()
        {
        }
    }

    private sealed class LoopbackConnection : IHttp3QuicConnection
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 443);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 9);

        public bool SupportsDatagrams => false;

        public long PeerMaxDatagramFrameSize => 0;

        public object? OneThreadLoop => null;

        public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => default;
    }

    /// <summary>
    ///     Minimal prior-knowledge h2c origin peer. Sends SETTINGS, decodes each request HEADERS
    ///     block (recording the headers), and answers with a 200 + "pong" response. In
    ///     <see cref="Mode.GoAwayAfterHeaders" /> it sends GOAWAY right after the request HEADERS.
    /// </summary>
    private sealed class H2Peer : IAsyncDisposable
    {
        internal enum Mode
        {
            Ok,
            GoAwayAfterHeaders,
            HoldOpen,
            InterimThenOk,
        }

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<Mode> _modes = new();
        private readonly ConcurrentQueue<List<(string Name, string Value)>> _requests = new();
        private readonly ConcurrentQueue<byte[]> _bodies = new();
        private Task? _loop;

        internal int Port { get; private set; }

        internal int RequestCount => _requests.Count;

        internal IReadOnlyList<List<(string Name, string Value)>> Requests => _requests.ToArray();

        internal IReadOnlyList<byte[]> Bodies => _bodies.ToArray();

        internal static async Task<H2Peer> Start(params Mode[] modes)
        {
            var peer = new H2Peer();
            foreach (var mode in modes)
                peer._modes.Enqueue(mode);
            if (modes.Length == 0)
                peer._modes.Enqueue(Mode.Ok);
            peer._listener.Start();
            peer.Port = ((IPEndPoint)peer._listener.LocalEndpoint).Port;
            peer._loop = peer.AcceptAsync();
            await Task.Yield();
            return peer;
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            if (_loop != null)
            {
                try
                {
                    await _loop;
                }
                catch (Exception)
                {
                    // Best effort.
                }
            }

            _cts.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync(_cts.Token);
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                    break;
                }

                if (!_modes.TryDequeue(out var mode))
                    mode = Mode.Ok;
                _ = ServeAsync(socket, mode);
            }
        }

        private async Task ServeAsync(Socket socket, Mode mode)
        {
            using var stream = new NetworkStream(socket, ownsSocket: true);
            try
            {
                await WriteFrame(stream, 4, 0, 0, ReadOnlyMemory<byte>.Empty);
                var decoder = new HpackDecoder(8192, 4096);
                var buffer = new byte[64 * 1024];
                var filled = 0;
                var skipPreface = true;
                var pending = new HashSet<int>();
                var bodies = new Dictionary<int, MemoryStream>();
                while (!_cts.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(filled), _cts.Token);
                    if (read <= 0)
                        return;
                    filled += read;
                    var offset = 0;
                    if (skipPreface)
                    {
                        if (filled < 24)
                            continue;
                        offset = 24;
                        skipPreface = false;
                    }

                    while (filled - offset >= 9)
                    {
                        var length = (buffer[offset] << 16) | (buffer[offset + 1] << 8) | buffer[offset + 2];
                        if (filled - offset < 9 + length)
                            break;
                        var type = buffer[offset + 3];
                        var flags = buffer[offset + 4];
                        var id = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset + 5, 4)) & 0x7fffffff;
                        var payload = buffer.AsSpan(offset + 9, length).ToArray();
                        offset += 9 + length;
                        if (id == 0)
                            continue;

                        if (type == 1)
                        {
                            var recorder = new HeaderRecorder();
                            decoder.Decode(payload, recorder);
                            decoder.EndHeaderBlock();
                            _requests.Enqueue(recorder.Headers);
                            if (mode == Mode.GoAwayAfterHeaders)
                            {
                                await WriteFrame(stream, 7, 0, 0, new byte[8]);
                                return;
                            }

                            if (mode == Mode.HoldOpen)
                                continue;

                            if ((flags & EndStream) != 0)
                            {
                                if (mode == Mode.InterimThenOk)
                                    await WriteInterim(stream, id);
                                await WriteResponse(stream, id);
                            }
                            else
                            {
                                pending.Add(id);
                                await WriteFrame(stream, 8, 0, 0, Increment(65535));
                                await WriteFrame(stream, 8, 0, id, Increment(65535));
                            }
                        }
                        else if (type == 0)
                        {
                            if (!bodies.TryGetValue(id, out var bodyStream))
                            {
                                bodyStream = new MemoryStream();
                                bodies[id] = bodyStream;
                            }

                            bodyStream.Write(payload);
                            if ((flags & EndStream) != 0 && pending.Remove(id))
                            {
                                _bodies.Enqueue(bodyStream.ToArray());
                                await WriteResponse(stream, id);
                            }
                        }
                    }

                    if (offset > 0 && offset < filled)
                        Buffer.BlockCopy(buffer, offset, buffer, 0, filled - offset);
                    filled -= offset;
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
            }
        }

        private static async Task WriteInterim(Stream stream, int streamId)
        {
            var encoder = new HpackEncoder(4096);
            using var encoded = new MemoryStream();
            using (var writer = new BinaryWriter(encoded, Encoding.ASCII, leaveOpen: true))
            {
                encoder.EncodeHeader(writer, StaticTable.KnownHeaderStatus, (ByteString)"103", false,
                    HpackUtil.IndexType.None);
                writer.Flush();
            }

            await WriteFrame(stream, 1, EndHeaders, streamId, encoded.ToArray());
        }

        private static async Task WriteResponse(Stream stream, int streamId)
        {
            var encoder = new HpackEncoder(4096);
            using var encoded = new MemoryStream();
            using (var writer = new BinaryWriter(encoded, Encoding.ASCII, leaveOpen: true))
            {
                encoder.EncodeHeader(writer, StaticTable.KnownHeaderStatus, (ByteString)"200", false,
                    HpackUtil.IndexType.None);
                encoder.EncodeHeader(writer, (ByteString)"content-length", (ByteString)"4", false,
                    HpackUtil.IndexType.None);
                writer.Flush();
            }

            await WriteFrame(stream, 1, EndHeaders, streamId, encoded.ToArray());
            await WriteFrame(stream, 0, EndStream, streamId, "pong"u8.ToArray());
        }

        private static byte[] Increment(int value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            return bytes;
        }

        private static async Task WriteFrame(Stream stream, byte type, byte flags, int streamId,
            ReadOnlyMemory<byte> payload)
        {
            var header = new byte[9];
            header[0] = (byte)(payload.Length >> 16);
            header[1] = (byte)(payload.Length >> 8);
            header[2] = (byte)payload.Length;
            header[3] = type;
            header[4] = flags;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), streamId);
            await stream.WriteAsync(header);
            if (!payload.IsEmpty)
                await stream.WriteAsync(payload);
        }

        private sealed class HeaderRecorder : IHeaderListener
        {
            internal List<(string Name, string Value)> Headers { get; } = new();

            public void AddHeader(ByteString name, ByteString value, bool sensitive)
                => Headers.Add((name.ToString(), value.ToString()));
        }
    }
}
#pragma warning restore CA1416
#pragma warning restore TWP001
