#pragma warning disable TWP001
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class H3OneThreadH2CoverageTests
{
    [TestMethod]
    public void Connection_InvalidSettingsFailWithMatchingErrorCodes()
    {
        using var flow = new H3OneThreadH2Connection();
        flow.OnPlaintext(Frame(Http2FrameType.Settings, 0, 0, SettingsPayload((4, 0x8000_0000L), (3, 10))));
        Assert.IsTrue(flow.IsClosed);
        Assert.AreEqual(3, ErrorCodeOf(ParseFrames(flow.TakeOutput())[0]));

        using var frame = new H3OneThreadH2Connection();
        frame.OnPlaintext(Frame(Http2FrameType.Settings, 0, 0, SettingsPayload((5, 100))));
        Assert.IsTrue(frame.IsClosed);
        Assert.AreEqual(1, ErrorCodeOf(ParseFrames(frame.TakeOutput())[0]));
    }

    [TestMethod]
    public void Connection_BadPingWindowRstAndGoAwayFailWithFrameSize()
    {
        foreach (var input in new[]
        {
            Frame(Http2FrameType.Ping, 0, 0, "123"u8),
            Frame(Http2FrameType.Ping, 0, 1, "12345678"u8),
            Frame(Http2FrameType.WindowUpdate, 0, 0, new byte[] { 0, 0, 0 }),
            Frame(Http2FrameType.RstStream, 0, 0, new byte[] { 0, 0, 0, 8 }),
            Frame(Http2FrameType.RstStream, 0, 1, new byte[] { 0, 0, 0 }),
            Frame(Http2FrameType.GoAway, 0, 1, new byte[8]),
            Frame(Http2FrameType.GoAway, 0, 0, new byte[4]),
        })
        {
            using var connection = new H3OneThreadH2Connection();
            connection.OnPlaintext(input);
            Assert.IsTrue(connection.IsClosed);
            Assert.AreEqual(6, ErrorCodeOf(ParseFrames(connection.TakeOutput())[0]));
        }
    }

    [TestMethod]
    public void Connection_HeadersAndDataProtocolViolationsFailConnection()
    {
        using var push = new H3OneThreadH2Connection();
        push.OnPlaintext(Frame(Http2FrameType.PushPromise, 0, 1, "x"u8));
        Assert.IsTrue(push.IsClosed);
        Assert.AreEqual(1, ErrorCodeOf(ParseFrames(push.TakeOutput())[0]));

        foreach (var input in new[]
        {
            Frame(Http2FrameType.Headers, 0, 0, HpackResponse(200)),
            Frame(Http2FrameType.Headers, 0, 2, HpackResponse(200)),
            Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.Padded, 1, ReadOnlySpan<byte>.Empty),
            Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.Padded, 1, new byte[] { 5, 0x88 }),
            Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.Priority, 1, new byte[] { 0, 0 }),
            Frame(Http2FrameType.Data, 0, 0, "x"u8),
            Frame(Http2FrameType.Data, (byte)Http2FrameFlag.Padded, 1, ReadOnlySpan<byte>.Empty),
            Frame(Http2FrameType.Data, (byte)Http2FrameFlag.Padded, 1, new byte[] { 5, (byte)'x' }),
        })
        {
            using var connection = new H3OneThreadH2Connection();
            connection.OnPlaintext(input);
            Assert.IsTrue(connection.IsClosed, "must reject malformed frame");
            Assert.AreEqual(1, ErrorCodeOf(ParseFrames(connection.TakeOutput())[0]));
        }

        using var pending = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        pending.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), sink, out var id);
        _ = pending.TakeOutput();
        var block = HpackResponse(200);
        pending.OnPlaintext(Frame(Http2FrameType.Headers, 0, id, block.AsSpan(0, 1)));
        pending.OnPlaintext(Frame(Http2FrameType.Headers, 0, id + 2, block));
        Assert.IsTrue(pending.IsClosed);
    }

    [TestMethod]
    public void Connection_ContinuationOverflowFailsWithFrameSize()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.Headers, 0, 1, new byte[16_384]));
        Assert.IsFalse(connection.IsClosed);
        connection.OnPlaintext(Frame(Http2FrameType.Continuation, 0, 1, new byte[16_384]));
        connection.OnPlaintext(Frame(Http2FrameType.Continuation, 0, 1, new byte[16_384]));
        connection.OnPlaintext(Frame(Http2FrameType.Continuation, 0, 1, new byte[16_384]));
        Assert.IsFalse(connection.IsClosed);
        connection.OnPlaintext(Frame(Http2FrameType.Continuation, 0, 1, new byte[1]));
        Assert.IsTrue(connection.IsClosed);
        Assert.AreEqual(6, ErrorCodeOf(ParseFrames(connection.TakeOutput())[0]));
    }

    [TestMethod]
    public void Connection_MalformedHpackBlockFailsWithProtocol()
    {
        foreach (var block in new[]
        {
            new byte[] { 0xFF, 0x00 },
            new byte[] { 0xBE, 0x00 },
        })
        {
            using var connection = new H3OneThreadH2Connection();
            var sink = new RecordingSink();
            connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), sink, out var id);
            _ = connection.TakeOutput();
            connection.OnPlaintext(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, id, block));
            Assert.IsTrue(connection.IsClosed);
            Assert.AreEqual(1, ErrorCodeOf(ParseFrames(connection.TakeOutput())[0]));
        }
    }

    [TestMethod]
    public void Connection_SinkExceptionsRemoveStreamWithoutClosing()
    {
        var headersSink = new ThrowingSink { ThrowOnHeaders = true };
        using (var connection = new H3OneThreadH2Connection())
        {
            connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), headersSink, out var id);
            _ = connection.TakeOutput();
            connection.OnPlaintext(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, id, HpackResponse(200)));
            Assert.IsFalse(connection.IsClosed);
            Assert.AreEqual(0, connection.ActiveStreams);
            Assert.AreEqual(1, headersSink.Resets.Count);
            Assert.AreEqual(1, headersSink.Resets[0].ErrorCode);
        }

        var dataSink = new ThrowingSink { ThrowOnData = true };
        using (var connection = new H3OneThreadH2Connection())
        {
            connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), dataSink, out var id);
            _ = connection.TakeOutput();
            connection.OnPlaintext(Frame(Http2FrameType.Data, 0, id, "x"u8));
            Assert.IsFalse(connection.IsClosed);
            Assert.AreEqual(0, connection.ActiveStreams);
            Assert.AreEqual(1, dataSink.Resets[0].ErrorCode);
        }

        var resetSink = new ThrowingSink { ThrowOnReset = true };
        using (var connection = new H3OneThreadH2Connection())
        {
            connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), resetSink, out var id);
            _ = connection.TakeOutput();
            connection.OnPlaintext(Frame(Http2FrameType.RstStream, 0, id, new byte[] { 0, 0, 0, 8 }));
            Assert.AreEqual(0, connection.ActiveStreams);
            connection.OnPlaintext(Frame(Http2FrameType.RstStream, 0, 999, new byte[] { 0, 0, 0, 8 }));
            Assert.IsFalse(connection.IsClosed);
        }
    }

    [TestMethod]
    public void Connection_DataForUnknownStreamOnlyAcknowledgesFlowControl()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.Data, 0, 7, "abc"u8));
        Assert.IsFalse(connection.IsClosed);
        var frames = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual(3, frames[0].Increment);
        Assert.AreEqual(3, frames[1].Increment);
    }

    [TestMethod]
    public void Connection_EmptyOutputClosedStartAndDisposedAbort()
    {
        using var connection = new H3OneThreadH2Connection();
        Assert.AreEqual(0, connection.TakeOutput().Length);
        connection.Abort(2);
        connection.Abort(3);
        Assert.IsTrue(connection.IsClosed);
        var goAway = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(Http2FrameType.GoAway, goAway[0].Type);
        connection.Start();
        Assert.IsFalse(connection.HasOutput);
        connection.OnPlaintext(Frame(Http2FrameType.Ping, 0, 0, "12345678"u8));
        Assert.IsFalse(connection.HasOutput);

        var disposed = new H3OneThreadH2Connection();
        disposed.Dispose();
        disposed.Abort(1);
    }

    [TestMethod]
    public void Connection_PartialFrameAfterHeaderIsBuffered()
    {
        using var connection = new H3OneThreadH2Connection();
        var frame = Frame(Http2FrameType.Ping, 0, 0, "12345678"u8);
        connection.OnPlaintext(frame.AsSpan(0, 13));
        Assert.IsFalse(connection.HasOutput);
        connection.OnPlaintext(frame.AsSpan(13));
        var frames = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(1, frames.Count);
        Assert.AreEqual(Http2FrameType.Ping, frames[0].Type);
    }

    [TestMethod]
    public void Connection_DefaultWriteBlockedPropertyIsUsed()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.TryOpenStream("GET", "https", "h", "/",
            Array.Empty<(string, string)>(), new DefaultSink(), out _);
        Assert.IsFalse(connection.AnyStreamWriteBlocked());
    }

    [TestMethod]
    public void Connection_TruncatedHeaderListFailsWithProtocol()
    {
        using var connection = new H3OneThreadH2Connection(maxDecodedHeaderListBytes: 8);
        connection.TryOpenStream("GET", "https", "h", "/",
            Array.Empty<(string, string)>(), new RecordingSink(), out var id);
        _ = connection.TakeOutput();
        connection.OnPlaintext(Frame(Http2FrameType.Headers,
            (byte)Http2FrameFlag.EndHeaders, id,
            HpackResponse(200, ("content-length", "0"))));
        Assert.IsTrue(connection.IsClosed);
        Assert.AreEqual(1, ErrorCodeOf(ParseFrames(connection.TakeOutput())[0]));
    }

    [TestMethod]
    public void Connection_SplitPingFrameIsBufferedUntilComplete()
    {
        using var connection = new H3OneThreadH2Connection();
        var frame = Frame(Http2FrameType.Ping, 0, 0, "12345678"u8);
        connection.OnPlaintext(frame.AsSpan(0, 5));
        Assert.IsFalse(connection.HasOutput);
        connection.OnPlaintext(frame.AsSpan(5));
        var frames = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(1, frames.Count);
        Assert.AreEqual(Http2FrameType.Ping, frames[0].Type);
    }

    [TestMethod]
    public void Connection_StreamWindowOverflowAndClamp()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), sink, out var id);
        _ = connection.TakeOutput();
        connection.OnPlaintext(Frame(Http2FrameType.WindowUpdate, 0, id, Increment(0x7fff_ffff)));
        Assert.AreEqual(0, connection.ActiveStreams);
        Assert.AreEqual(1, sink.Resets.Count);
        Assert.AreEqual(3, sink.Resets[0].ErrorCode);

        using var second = new H3OneThreadH2Connection();
        var sink2 = new RecordingSink();
        second.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), sink2, out var id2);
        _ = second.TakeOutput();
        second.OnPlaintext(Frame(Http2FrameType.WindowUpdate, 0, id2, Increment(2_000_000_000)));
        Assert.AreEqual(2_000_065_535, second.StreamSendWindow(id2));
        second.OnPlaintext(Frame(Http2FrameType.Settings, 0, 0, SettingsPayload((4, 2_147_483_647L))));
        Assert.AreEqual(2_147_483_647, second.StreamSendWindow(id2));
        Assert.IsFalse(second.IsClosed);
    }

    [TestMethod]
    public void Connection_AnyStreamWriteBlockedReflectsSink()
    {
        using var connection = new H3OneThreadH2Connection();
        Assert.IsFalse(connection.AnyStreamWriteBlocked());
        connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), new BlockedSink(), out _);
        Assert.IsTrue(connection.AnyStreamWriteBlocked());
    }

    [TestMethod]
    public void Pool_CoversEvictionDialAndFullCapBranches()
    {
        using var pool = new H3OneThreadH2Pool(maxPerKey: 1);
        Assert.AreEqual(0, pool.ConnectionCount);
        Assert.IsFalse(pool.TryOpen("missing", "GET", "https", "h", "/",
            Array.Empty<(string, string)>(), new RecordingSink(), out _, out _));
        pool.EvictClosed("missing");

        var first = new FakeOwner(new H3OneThreadH2Connection());
        Assert.IsTrue(pool.Add("key", first));
        Assert.AreEqual(1, pool.ConnectionCount);
        first.ClosedForTest = true;
        Assert.IsFalse(pool.TryOpen("key", "GET", "https", "h", "/",
            Array.Empty<(string, string)>(), new RecordingSink(), out _, out _));
        Assert.IsTrue(first.Closed);

        var second = new FakeOwner(new H3OneThreadH2Connection());
        Assert.IsTrue(pool.Add("key", second));
        Assert.IsFalse(pool.TryOpen("key", "GET", "https", "h", "/",
            Array.Empty<(string, string)>(), null!, out _, out _));
        second.ClosedForTest = true;
        pool.EvictClosed("key");
        Assert.AreEqual(0, pool.ConnectionCountFor("key"));
        pool.EvictClosed("key");

        Assert.IsTrue(pool.TryBeginDial("busy"));
        var busy = new FakeOwner(new H3OneThreadH2Connection());
        Assert.IsTrue(pool.Add("busy", busy));
        busy.Connection.TryOpenStream("GET", "https", "h", "/",
            Array.Empty<(string, string)>(), new RecordingSink(), out _);
        Assert.IsTrue(pool.TryBeginDial("busy"));
        Assert.IsFalse(pool.Add("busy", new FakeOwner(new H3OneThreadH2Connection())));
        Assert.IsFalse(pool.IsDialingForTest("busy"));
    }

    [TestMethod]
    public void Request_CoversWrongStreamResetAndDisposePaths()
    {
        var stream = new Http3QuicStream(new MemoryStream(), requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var owner = new FakeOwner(connection);
        var failed = 0;
        var request = new H3OneThreadH2Request(null, stream, default, null, (_, _) => failed++);
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, owner);
        _ = connection.TakeOutput();
        Assert.AreEqual(id, request.StreamId);

        request.OnHeaders(id + 2, HpackResponse(200), 1, 200, false);
        request.OnData(id + 2, "x"u8, false);
        Assert.AreEqual(0, owner.Cancels);
        Assert.AreEqual(0, failed);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var stream2 = new Http3QuicStream(new MemoryStream(), requiresExplicitFlush: false, atReadEnd: true);
        var cancelOwner = new FakeOwner(new H3OneThreadH2Connection());
        var cancelled = 0;
        var cancelledRequest = new H3OneThreadH2Request(null, stream2, cts.Token, null, (_, _) => cancelled++);
        var streamId = 1;
        cancelledRequest.Bind(streamId, cancelOwner);
        cancelledRequest.OnHeaders(streamId, HpackResponse(200), 1, 200, false);
        Assert.AreEqual(1, cancelOwner.Cancels);
        Assert.AreEqual(1, cancelled);
        cancelledRequest.Dispose();
    }

    [TestMethod]
    public async Task Request_PendingWriteCompletesAndSignalsUnblockedThenDisposeClearsQueue()
    {
        var blocking = new BlockingWriteStream();
        var stream = new Http3QuicStream(blocking, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var owner = new FakeOwner(connection);
        var request = new H3OneThreadH2Request(null, stream, default, null, (_, _) => { });
        Assert.IsTrue(connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, owner);
        _ = connection.TakeOutput();

        connection.OnPlaintext(Frame(Http2FrameType.Data, 0, id, "first"u8));
        Assert.IsTrue(request.IsWriteBlocked);
        blocking.Complete();
        await WaitUntil(() => !request.IsWriteBlocked);
        await WaitUntil(() => owner.Unblocked >= 1);
        Assert.IsTrue(owner.Unblocked >= 1, "the origin must be told the stream unblocked");
        request.Dispose();

        var blocking2 = new BlockingWriteStream();
        var stream2 = new Http3QuicStream(blocking2, requiresExplicitFlush: false, atReadEnd: true);
        var owner2 = new FakeOwner(connection);
        var failed = 0;
        var request2 = new H3OneThreadH2Request(null, stream2, default, null, (_, _) => failed++);
        connection.TryOpenStream("GET", "https", "h", "/", Array.Empty<(string, string)>(), new RecordingSink(), out _);
        _ = connection.TakeOutput();
        var secondId = 3;
        request2.Bind(secondId, owner2);
        request2.OnData(secondId, "a"u8, false);
        request2.OnData(secondId, "b"u8, false);
        request2.OnReset(secondId, 8);
        Assert.AreEqual(1, failed);
        Assert.AreEqual(0, request2.PendingFramesForTest);

        var blocking3 = new BlockingWriteStream();
        var stream3 = new Http3QuicStream(blocking3, requiresExplicitFlush: false, atReadEnd: true);
        var request3 = new H3OneThreadH2Request(null, stream3, default);
        request3.Bind(5, null);
        request3.OnData(5, "x"u8, false);
        request3.OnData(5, "y"u8, false);
        request3.Dispose();
        blocking3.Complete();
        await Task.Delay(50);
    }

    [TestMethod]
    public void Request_SynchronousWriteFailureFailsRequest()
    {
        var stream = new Http3QuicStream(new ThrowingSyncStream(), requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var failed = 0;
        var request = new H3OneThreadH2Request(null, stream, default, null, (_, _) => failed++);
        request.Bind(1, null);
        request.OnData(1, "x"u8, false);
        Assert.AreEqual(1, failed);
    }

    [TestMethod]
    public async Task Request_AsyncWriteFailureAndDeferredFinishWrite()
    {
        var blocking = new BlockingWriteStream();
        var stream = new Http3QuicStream(blocking, requiresExplicitFlush: false, atReadEnd: true);
        using var connection = new H3OneThreadH2Connection();
        var failed = 0;
        var request = new H3OneThreadH2Request(null, stream, default, null, (_, _) => failed++);
        request.Bind(1, null);
        request.OnData(1, "x"u8, false);
        Assert.IsTrue(request.IsWriteBlocked);
        blocking.Fail(new IOException("write fault"));
        await WaitUntil(() => failed == 1);
        Assert.AreEqual(1, failed);

        var blocking2 = new BlockingWriteStream();
        var stream2 = new Http3QuicStream(blocking2, requiresExplicitFlush: false, atReadEnd: true);
        var loop = new DeferredLoop();
        var request2 = new H3OneThreadH2Request(loop, stream2, default);
        request2.Bind(1, null);
        request2.OnData(1, "y"u8, false);
        blocking2.Complete();
        await WaitUntil(() => loop.Posted.Count > 0);
        Assert.IsTrue(loop.Posted.Count > 0);
        request2.Dispose();
        loop.RunPosted();
    }

    [TestMethod]
    public async Task Origin_WriteArmedFlushPaths()
    {
        await using var pair = await H2OriginPair.ConnectAsync();
        pair.Connection.TcpSocket.SendBufferSize = 4096;
        pair.ServerSocket.ReceiveBufferSize = 4096;
        var loop = new FakeLoop { IsCurrent = true };
        var origin = new H3OneThreadH2Origin(loop, null, "key", pair.Proxy, pair.Connection, pair.Client!);
        Assert.IsTrue(origin.Start());
        var sink = new RecordingSink();
        var pad = new string('a', 16_000);
        var armed = false;
        for (var i = 0; i < 120 && !armed; i++)
        {
            if (!origin.Connection.TryOpenStream("GET", "https", "localhost", "/",
                new[] { ("x-pad", pad) }, sink, out _))
            {
                break;
            }

            origin.TryFlushOutput();
            armed = origin.IsWriteArmedForTest;
        }

        Assert.IsTrue(armed, $"a small send buffer must make the write arm (closed={origin.IsClosed})");
        origin.TryFlushOutput();
        origin.OnReady(1);
        origin.OnWritable(1);

        var drain = Task.Run(async () =>
        {
            try
            {
                var buffer = new byte[65_536];
                while (true)
                {
                    var read = await pair.Server.ReadAsync(buffer);
                    if (read == 0)
                    {
                        break;
                    }
                }
            }
            catch (Exception)
            {
            }
        });
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (origin.IsWriteArmedForTest && DateTime.UtcNow < deadline)
        {
            origin.OnWritable(1);
            await Task.Delay(5);
        }

        Assert.IsFalse(origin.IsWriteArmedForTest, "draining the peer must clear the write arm");
        origin.Close();
        await Task.Yield();
        _ = drain;
    }

    [TestMethod]
    public async Task Origin_SocketClosedFlushAndReadFailurePaths()
    {
        await using (var pair = await H2OriginPair.ConnectAsync())
        {
            var loop = new FakeLoop { IsCurrent = true };
            var origin = new H3OneThreadH2Origin(loop, null, "flush", pair.Proxy, pair.Connection, pair.Client!);
            Assert.IsTrue(origin.Connection.TryOpenStream("GET", "https", "localhost", "/",
                Array.Empty<(string, string)>(), new RecordingSink(), out _));
            pair.Connection.TcpSocket.Dispose();
            origin.OnWritable(1);
            Assert.IsTrue(origin.IsClosed);
        }

        await using (var pair = await H2OriginPair.ConnectAsync())
        {
            var loop = new FakeLoop { IsCurrent = true };
            var origin = new H3OneThreadH2Origin(loop, null, "read", pair.Proxy, pair.Connection, pair.Client!);
            pair.Connection.TcpSocket.Dispose();
            origin.OnWritable(1);
            Assert.IsTrue(origin.IsClosed);
        }

        await using (var pair = await H2OriginPair.ConnectAsync())
        {
            var loop = new FakeLoop { IsCurrent = true };
            var origin = new H3OneThreadH2Origin(loop, null, "tls", pair.Proxy, pair.Connection, pair.Client!);
            pair.Client!.Dispose();
            Assert.IsTrue(origin.Connection.TryOpenStream("GET", "https", "localhost", "/",
                Array.Empty<(string, string)>(), new RecordingSink(), out _));
            Assert.IsFalse(origin.TryFlushOutput());
            Assert.IsTrue(origin.IsClosed);
        }
    }

    [TestMethod]
    public async Task Dialer_PlaintextOriginReleasesAndFailureReturnsNonDetachable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        using var client = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        using var cts = new CancellationTokenSource();
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, cts, null, "127.0.0.1", port,
            new IPEndPoint(IPAddress.Loopback, 12345), new IPEndPoint(IPAddress.Loopback, 4433));
        var accept = listener.AcceptTcpClientAsync();
        var target = new Http3OriginBridge.FlatOriginTarget
        {
            Host = "127.0.0.1",
            Port = port,
            IsHttps = false,
            HostHeader = "127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var (connection, tls, nonDetachable) = await H3OneThreadH2Dialer.DialAsync(
            proxy, client, endPoint, target, auth, default);
        Assert.IsNull(connection);
        Assert.IsNull(tls);
        Assert.IsTrue(nonDetachable);
        using var accepted = await accept;

        var badTarget = new Http3OriginBridge.FlatOriginTarget
        {
            Host = "127.0.0.1",
            Port = 1,
            IsHttps = true,
            HostHeader = "127.0.0.1:1",
        };
        var failed = await H3OneThreadH2Dialer.DialAsync(proxy, client, endPoint, badTarget, auth, default);
        Assert.IsNull(failed.Connection);
        Assert.IsNull(failed.Tls);
        Assert.IsFalse(failed.NonDetachable);
    }

    [TestMethod]
    public async Task Origin_TlsCloseNotifyResetAndDisposedTlsClosePaths()
    {
        await using (var pair = await H2OriginPair.ConnectAsync())
        {
            var loop = new FakeLoop { IsCurrent = true };
            var origin = new H3OneThreadH2Origin(loop, null, "close", pair.Proxy, pair.Connection, pair.Client!);
            Assert.IsTrue(origin.Start());
            _ = await pair.ReadServerPlainAsync(128);
            pair.Server.Dispose();
            pair.ServerSocket.Close();
            loop.Fire(origin.Fd);
            Assert.IsTrue(origin.IsClosed);
        }

        await using (var pair = await H2OriginPair.ConnectAsync())
        {
            var loop = new FakeLoop { IsCurrent = true };
            var origin = new H3OneThreadH2Origin(loop, null, "reset", pair.Proxy, pair.Connection, pair.Client!);
            Assert.IsTrue(origin.Start());
            pair.Connection.TcpSocket.SendBufferSize = 4096;
            pair.ServerSocket.ReceiveBufferSize = 4096;
            var pad = new string('a', 16_000);
            for (var i = 0; i < 120 && !origin.IsWriteArmedForTest; i++)
            {
                if (!origin.Connection.TryOpenStream("GET", "https", "localhost", "/",
                    new[] { ("x-pad", pad) }, new RecordingSink(), out _))
                {
                    break;
                }

                origin.TryFlushOutput();
            }

            pair.ServerSocket.LingerState = new LingerOption(true, 0);
            pair.ServerSocket.Close();
            await Task.Delay(50);
            origin.OnReady(1);
            origin.OnWritable(1);
            origin.TryFlushOutput();
            Assert.IsTrue(origin.IsClosed);
        }

        await using (var pair = await H2OriginPair.ConnectAsync())
        {
            var loop = new FakeLoop { IsCurrent = true };
            var origin = new H3OneThreadH2Origin(loop, null, "disposed", pair.Proxy, pair.Connection, pair.Client!);
            Assert.IsTrue(origin.Start());
            pair.Client!.Dispose();
            origin.OnWritable(1);
            origin.TryFlushOutput();
            origin.Close();
        }
    }

    [TestMethod]
    public async Task Origin_PumpReadStopsWhileStreamIsWriteBlocked()
    {
        await using var pair = await H2OriginPair.ConnectAsync();
        var loop = new FakeLoop { IsCurrent = true };
        var origin = new H3OneThreadH2Origin(loop, null, "key", pair.Proxy, pair.Connection, pair.Client!);
        Assert.IsTrue(origin.Start());
        var blocking = new BlockingWriteStream();
        var outStream = new Http3QuicStream(blocking, requiresExplicitFlush: false, atReadEnd: true);
        var request = new H3OneThreadH2Request(loop, outStream, default);
        Assert.IsTrue(origin.Connection.TryOpenStream("GET", "https", "localhost", "/",
            Array.Empty<(string, string)>(), request, out var id));
        request.Bind(id, origin);
        Assert.IsTrue(origin.TryFlushOutput());
        _ = await pair.ReadServerPlainAsync(128);

        await pair.Server.WriteAsync(Frame(Http2FrameType.Data, 0, id, "body"u8));
        loop.Fire(origin.Fd);
        Assert.IsTrue(request.IsWriteBlocked);
        blocking.Complete();
        await WaitUntil(() => !request.IsWriteBlocked);
        request.Dispose();
        origin.Close();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }
    }

    [TestMethod]
    public async Task Origin_ClosedOriginGuardsAndUnblockedPaths()
    {
        await using var pair = await H2OriginPair.ConnectAsync();
        var loop = new FakeLoop { IsCurrent = true };
        using var pool = new H3OneThreadH2Pool();
        var origin = new H3OneThreadH2Origin(loop, pool, "key", pair.Proxy, pair.Connection, pair.Client!);
        Assert.IsTrue(pool.Add("key", origin));
        Assert.IsTrue(origin.Start());
        origin.OnStreamUnblocked();
        loop.IsCurrent = false;
        origin.OnStreamUnblocked();
        loop.IsCurrent = true;

        origin.Close();
        Assert.IsFalse(origin.Start());
        Assert.IsFalse(origin.TryFlushOutput());
        origin.OnReady(1);
        origin.OnWritable(1);
        origin.CancelStream(1);
        origin.OnStreamUnblocked();
        origin.Close();
        Assert.IsTrue(origin.IsClosed);
    }

    private static byte[] Frame(Http2FrameType type, byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];
        H3OneThreadH2Connection.WriteFrameHeader(frame, payload.Length, type, flags, streamId);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static byte[] SettingsPayload(params (int Id, long Value)[] settings)
    {
        var payload = new byte[settings.Length * 6];
        for (var i = 0; i < settings.Length; i++)
        {
            var at = i * 6;
            payload[at] = (byte)((settings[i].Id >> 8) & 0xff);
            payload[at + 1] = (byte)(settings[i].Id & 0xff);
            payload[at + 2] = (byte)((settings[i].Value >> 24) & 0xff);
            payload[at + 3] = (byte)((settings[i].Value >> 16) & 0xff);
            payload[at + 4] = (byte)((settings[i].Value >> 8) & 0xff);
            payload[at + 5] = (byte)(settings[i].Value & 0xff);
        }

        return payload;
    }

    private static byte[] Increment(int value) =>
        new[]
        {
            (byte)((value >> 24) & 0x7f),
            (byte)((value >> 16) & 0xff),
            (byte)((value >> 8) & 0xff),
            (byte)(value & 0xff),
        };

    private static long ErrorCodeOf(ParsedFrame frame) =>
        ((long)frame.Payload[4] << 24) | ((long)frame.Payload[5] << 16)
        | ((long)frame.Payload[6] << 8) | frame.Payload[7];

    private static byte[] HpackResponse(int status, params (string Name, string Value)[] headers)
    {
        using var stream = new MemoryStream();
        if (status == 200)
        {
            stream.WriteByte(0x88);
        }
        else
        {
            stream.WriteByte(0);
            WriteString(stream, ":status");
            WriteString(stream, status.ToString());
        }

        foreach (var (name, value) in headers)
        {
            stream.WriteByte(0);
            WriteString(stream, name);
            WriteString(stream, value);
        }

        return stream.ToArray();
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.WriteByte((byte)bytes.Length);
        stream.Write(bytes);
    }

    private static List<ParsedFrame> ParseFrames(byte[] data)
    {
        var frames = new List<ParsedFrame>();
        var offset = 0;
        while (offset + 9 <= data.Length)
        {
            var length = (data[offset] << 16) | (data[offset + 1] << 8) | data[offset + 2];
            var type = (Http2FrameType)data[offset + 3];
            var flags = data[offset + 4];
            var streamId = ((data[offset + 5] & 0x7f) << 24) | (data[offset + 6] << 16)
                | (data[offset + 7] << 8) | data[offset + 8];
            var payload = data.AsSpan(offset + 9, length).ToArray();
            frames.Add(new ParsedFrame(type, flags, streamId, payload,
                payload.Length == 4 ? ((payload[0] & 0x7f) << 24) | (payload[1] << 16) | (payload[2] << 8) | payload[3] : 0));
            offset += 9 + length;
        }

        return frames;
    }

    private sealed record ParsedFrame(Http2FrameType Type, byte Flags, int StreamId, byte[] Payload, int Increment);

    private class RecordingSink : IH3OneThreadH2StreamSink
    {
        internal List<(int StreamId, long ErrorCode)> Resets { get; } = new();

        public virtual bool IsWriteBlocked => false;

        public virtual void OnHeaders(int streamId, byte[] qpack, int length, int statusCode, bool endStream)
        {
        }

        public virtual void OnData(int streamId, ReadOnlySpan<byte> payload, bool endStream)
        {
        }

        public virtual void OnReset(int streamId, long errorCode) => Resets.Add((streamId, errorCode));
    }

    private sealed class ThrowingSink : RecordingSink
    {
        internal bool ThrowOnHeaders { get; set; }

        internal bool ThrowOnData { get; set; }

        internal bool ThrowOnReset { get; set; }

        public override void OnHeaders(int streamId, byte[] qpack, int length, int statusCode, bool endStream)
        {
            if (ThrowOnHeaders)
            {
                throw new InvalidOperationException("headers");
            }
        }

        public override void OnData(int streamId, ReadOnlySpan<byte> payload, bool endStream)
        {
            if (ThrowOnData)
            {
                throw new InvalidOperationException("data");
            }
        }

        public override void OnReset(int streamId, long errorCode)
        {
            if (ThrowOnReset)
            {
                throw new InvalidOperationException("reset");
            }

            base.OnReset(streamId, errorCode);
        }
    }

    private sealed class BlockedSink : RecordingSink
    {
        public override bool IsWriteBlocked => true;
    }

    private sealed class DefaultSink : IH3OneThreadH2StreamSink
    {
        public void OnHeaders(int streamId, byte[] qpack, int length, int statusCode, bool endStream)
        {
        }

        public void OnData(int streamId, ReadOnlySpan<byte> payload, bool endStream)
        {
        }

        public void OnReset(int streamId, long errorCode)
        {
        }
    }

    private sealed class FakeOwner : IH3OneThreadH2Owner
    {
        internal FakeOwner(H3OneThreadH2Connection connection) => Connection = connection;

        public H3OneThreadH2Connection Connection { get; }

        public bool IsClosed => ClosedForTest || Connection.IsClosed;

        internal bool ClosedForTest { get; set; }

        internal bool Closed { get; private set; }

        internal int Cancels { get; private set; }

        internal int Unblocked { get; private set; }

        public bool TryFlushOutput() => true;

        public void CancelStream(int streamId)
        {
            Cancels++;
            Connection.TryCancelStream(streamId, 8);
        }

        public void OnStreamUnblocked() => Unblocked++;

        public void Close()
        {
            Closed = true;
            if (!Connection.IsClosed)
            {
                Connection.Abort(2);
            }
        }
    }

    private sealed class FakeLoop : IH3OneThreadH2Loop
    {
        private readonly Dictionary<int, Action<uint>> _handlers = new();

        public bool IsCurrent { get; set; } = true;

        public void WatchOrigin(int fd, Action<uint> onReady) => _handlers[fd] = onReady;

        public void SetOriginHandler(int fd, Action<uint> onReady) => _handlers[fd] = onReady;

        public void ModifyOrigin(int fd, bool write)
        {
        }

        public void UnwatchOrigin(int fd) => _handlers.Remove(fd);

        public void Post(Action work) => work();

        internal void Fire(int fd)
        {
            if (_handlers.TryGetValue(fd, out var handler))
            {
                handler(1);
            }
        }
    }

    private sealed class DeferredLoop : IH3OneThreadH2Loop
    {
        public bool IsCurrent => false;

        internal List<Action> Posted { get; } = new();

        public void WatchOrigin(int fd, Action<uint> onReady)
        {
        }

        public void SetOriginHandler(int fd, Action<uint> onReady)
        {
        }

        public void ModifyOrigin(int fd, bool write)
        {
        }

        public void UnwatchOrigin(int fd)
        {
        }

        public void Post(Action work) => Posted.Add(work);

        internal void RunPosted()
        {
            var actions = Posted.ToArray();
            Posted.Clear();
            foreach (var action in actions)
            {
                action();
            }
        }
    }

    private sealed class ThrowingSyncStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("sync write");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("sync write");
    }

    private sealed class BlockingWriteStream : Stream
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(_gate.Task);

        internal void Complete() => _gate.TrySetResult();

        internal void Fail(Exception ex) => _gate.TrySetException(ex);
    }

    private sealed class H2OriginPair : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly TcpClient _accepted;
        private readonly X509Certificate2 _certificate;

        private H2OriginPair(ProxyServer proxy, TcpListener listener, TcpClient accepted,
            X509Certificate2 certificate, Socket serverSocket, TlsStream server,
            TcpServerConnection connection, H3OneThreadOriginTls? client)
        {
            Proxy = proxy;
            _listener = listener;
            _accepted = accepted;
            _certificate = certificate;
            ServerSocket = serverSocket;
            Server = server;
            Connection = connection;
            Client = client;
        }

        internal ProxyServer Proxy { get; }

        internal Socket ServerSocket { get; }

        internal TlsStream Server { get; }

        internal TcpServerConnection Connection { get; }

        internal H3OneThreadOriginTls? Client { get; }

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            _accepted.Dispose();
            _listener.Stop();
            Proxy.Dispose();
            _certificate.Dispose();
            await Task.CompletedTask;
        }

        internal async Task<string> ReadServerPlainAsync(int maxBytes)
        {
            var buffer = new byte[maxBytes];
            var read = await Server.ReadAsync(buffer);
            return Encoding.ASCII.GetString(buffer, 0, read);
        }

        internal static async Task<H2OriginPair> ConnectAsync()
        {
            var certificate = CreateCertificate();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accept = listener.AcceptTcpClientAsync();
            var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            var accepted = await accept;
            var server = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: true);
            var clientTls = new TlsStream(clientTcp.GetStream(), leaveInnerStreamOpen: true);
            await Task.WhenAll(
                server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                }),
                clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                }));
            var proxy = new ProxyServer(false, false, false);
            var stream = new HttpServerStream(proxy, clientTls, new DefaultBufferPool(), default);
            var connection = new TcpServerConnection(proxy, clientTcp.Client, stream, "localhost",
                ((IPEndPoint)listener.LocalEndpoint).Port, true, SslApplicationProtocol.Http2,
                new Version(2, 0), null, null, "h2-origin-test");
            var attached = H3OneThreadOriginTls.TryAttach(connection);
            clientTcp.Client.Blocking = false;
            return new H2OriginPair(proxy, listener, accepted, certificate, accepted.Client, server,
                connection, attached);
        }

        private static X509Certificate2 CreateCertificate()
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost",
                rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        }
    }
}
