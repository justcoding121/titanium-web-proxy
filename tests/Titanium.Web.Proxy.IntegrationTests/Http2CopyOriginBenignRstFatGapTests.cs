using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Fat <c>Http2Helper.Copy</c> suite: origin RST_STREAM with NO_ERROR / CANCEL /
///     STREAM_CLOSED after a completed response must be absorbed so the client still
///     receives the body (HttpClient otherwise fails mid-CopyTo).
/// </summary>
[DoNotParallelize]
[TestClass]
public class Http2CopyOriginBenignRstFatGapTests
{
    private static TestServer sharedServer = null!;

    [ClassInitialize]
    public static void ClassSetup(TestContext _) =>
        sharedServer = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup() => sharedServer?.Dispose();

    private static async Task AssertBenignOriginRstStillDeliversBodyAsync(Http2ErrorCode error)
    {
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, _, _) = await conn.ReadRequestAsync();
                var payload = Encoding.UTF8.GetBytes("benign-rst-body");
                var resp = conn.EncodeHeaders(
                    [(":status", "200"), ("content-length", payload.Length.ToString())], []);
                await conn.WriteHeaderBlockAsync(streamId, resp, endStream: false);
                await conn.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, payload);

                var rst = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(rst, (int)error);
                await conn.WriteFrameAsync(Http2FrameType.RstStream, streamId, (Http2FrameFlag)0, rst);
            }
        });

        using var suite = new TestSuite(sharedServer);
        var proxy = suite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttpInterception = true;

        using var client = TestHelper.GetHttp2Client(proxy);
        using var response = await client.GetAsync(origin.Url + "rst");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode,
            $"Origin RST {error} after END_STREAM must not fail the client response.");
        Assert.AreEqual("benign-rst-body", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    ///     Bug class: origin RST_STREAM(NO_ERROR) after a finished response is relayed to the
    ///     client and HttpClient fails despite a complete body.
    /// </summary>
    [TestMethod]
    [Timeout(30_000)]
    public Task OriginRst_NoError_AfterCompleteResponse_ClientStillGetsBody() =>
        AssertBenignOriginRstStillDeliversBodyAsync(Http2ErrorCode.NoError);

    /// <summary>
    ///     Bug class: origin RST_STREAM(CANCEL) after END_STREAM is treated as a hard failure.
    /// </summary>
    [TestMethod]
    [Timeout(30_000)]
    public Task OriginRst_Cancel_AfterCompleteResponse_ClientStillGetsBody() =>
        AssertBenignOriginRstStillDeliversBodyAsync(Http2ErrorCode.Cancel);

    /// <summary>
    ///     Bug class: origin RST_STREAM(STREAM_CLOSED) after END_STREAM is treated as a hard failure.
    /// </summary>
    [TestMethod]
    [Timeout(30_000)]
    public Task OriginRst_StreamClosed_AfterCompleteResponse_ClientStillGetsBody() =>
        AssertBenignOriginRstStillDeliversBodyAsync(Http2ErrorCode.StreamClosed);

    /// <summary>
    ///     Bug class: HEADERS-only 204 followed by origin RST(NO_ERROR) fails the next stream
    ///     on the same connection.
    /// </summary>
    [TestMethod]
    [Timeout(30_000)]
    public async Task OriginRst_NoError_After204_NextStreamStillWorks()
    {
        var hits = 0;
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, headers, _) = await conn.ReadRequestAsync();
                System.Threading.Interlocked.Increment(ref hits);
                var path = headers.First(h => h.Name == ":path").Value;
                if (path.Contains("first", StringComparison.Ordinal))
                {
                    var resp = conn.EncodeHeaders([(":status", "204")], []);
                    await conn.WriteHeaderBlockAsync(streamId, resp, endStream: true);
                    var rst = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(rst, (int)Http2ErrorCode.NoError);
                    await conn.WriteFrameAsync(Http2FrameType.RstStream, streamId, (Http2FrameFlag)0, rst);
                }
                else
                {
                    var payload = Encoding.UTF8.GetBytes("second");
                    var resp = conn.EncodeHeaders(
                        [(":status", "200"), ("content-length", payload.Length.ToString())], []);
                    await conn.WriteHeaderBlockAsync(streamId, resp, endStream: false);
                    await conn.WriteFrameAsync(Http2FrameType.Data, streamId, Http2FrameFlag.EndStream, payload);
                }
            }
        });

        using var suite = new TestSuite(sharedServer);
        var proxy = suite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttpInterception = true;

        using var client = TestHelper.GetHttp2Client(proxy);
        using (var first = await client.GetAsync(origin.Url + "first"))
            Assert.AreEqual(HttpStatusCode.NoContent, first.StatusCode);
        using var second = await client.GetAsync(origin.Url + "second");
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("second", await second.Content.ReadAsStringAsync());
        Assert.AreEqual(2, hits);
    }

    /// <summary>
    ///     Owns the only read loop on a raw connection, so a test can wait for a frame with a deadline
    ///     without abandoning a read: <c>SslStream</c> refuses a second read while one is pending, and
    ///     <see cref="Task.WaitAsync(TimeSpan)" /> leaves the abandoned read in place.
    /// </summary>
    private sealed class FramePump : IDisposable
    {
        private readonly System.Threading.Channels.Channel<Http2RawFrame.Frame> frames =
            System.Threading.Channels.Channel.CreateUnbounded<Http2RawFrame.Frame>(
                new System.Threading.Channels.UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = true
                });

        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;

        public FramePump(Http2RawFrame.Connection connection)
        {
            loop = Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var frame = await connection.ReadFrameAsync().ConfigureAwait(false);
                        await frames.Writer.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                    // The connection ended (or the test disposed it); the channel completes below.
                }
                finally
                {
                    frames.Writer.TryComplete();
                }
            });
        }

        /// <summary>
        ///     Reads the next frame, or returns <see langword="null" /> when none arrives within
        ///     <paramref name="wait" /> or the connection ends. The read loop is never abandoned.
        /// </summary>
        public async Task<Http2RawFrame.Frame?> NextAsync(TimeSpan wait)
        {
            using var timeout = new CancellationTokenSource(wait);
            try
            {
                if (!await frames.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                    return null;

                return frames.Reader.TryRead(out var frame) ? frame : null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            stop.Dispose();
            frames.Writer.TryComplete();
            try
            {
                loop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // The loop already ended; nothing to observe.
            }
        }
    }

    /// <summary>
    ///     Reads frames for <paramref name="streamId" /> until it has been quiet for
    ///     <paramref name="quietFor" />, so a reset the proxy sends in reaction to a *later* client frame
    ///     is still observed. Returns the response body and every RST_STREAM code seen for the stream.
    /// </summary>
    private static async Task<(string Body, List<Http2ErrorCode> Resets)> DrainUntilQuietAsync(
        FramePump pump, int streamId, TimeSpan quietFor, TimeSpan overall)
    {
        var body = new StringBuilder();
        var resets = new List<Http2ErrorCode>();
        var deadline = DateTime.UtcNow + overall;
        while (DateTime.UtcNow < deadline)
        {
            var budget = DateTime.UtcNow + quietFor;
            if (budget > deadline)
                budget = deadline;

            var frame = await pump.NextAsync(budget - DateTime.UtcNow);
            if (frame is not { } next)
            {
                // Quiet for the whole grace window (or the peer closed): nothing more for this stream.
                break;
            }

            if (next.StreamId != streamId)
                continue;

            if (next.Type == Http2FrameType.RstStream)
            {
                resets.Add((Http2ErrorCode)BinaryPrimitives.ReadInt32BigEndian(next.Payload.AsSpan(0, 4)));
                continue;
            }

            if (next.Type == Http2FrameType.Data)
                body.Append(Encoding.UTF8.GetString(next.Payload));
        }

        return (body.ToString(), resets);
    }

    /// <summary>
    ///     Bug class: an origin that answers while the request body is still being uploaded, then resets
    ///     the stream (NO_ERROR / CANCEL), made the proxy tear the stream shell down mid-upload. Every
    ///     remaining client DATA frame then landed on a "closed" stream and earned
    ///     <c>RST_STREAM(STREAM_CLOSED)</c>, which HttpClient reports as
    ///     "Error while copying content to a stream" — the 0.84–1.00 % error rate on the
    ///     <c>h2tls-h2tls-early64k</c> row.
    ///     <para>
    ///         The fix keeps the shell registered with the request half abandoned, so the trailing DATA
    ///         is drained for flow-control credit without ever being forwarded, and the single finalize
    ///         happens on the client's own END_STREAM.
    ///     </para>
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public Task OriginEarlyAnswerThenRst_NoError_TrailingUploadDrainedWithoutReset() =>
        AssertEarlyAnswerRstDrainsTrailingUploadAsync(Http2ErrorCode.NoError, interception: false);

    /// <summary>Same defect, origin using CANCEL instead of NO_ERROR for the post-response reset.</summary>
    [TestMethod]
    [Timeout(60_000)]
    public Task OriginEarlyAnswerThenRst_Cancel_TrailingUploadDrainedWithoutReset() =>
        AssertEarlyAnswerRstDrainsTrailingUploadAsync(Http2ErrorCode.Cancel, interception: false);

    /// <summary>
    ///     Same defect on the intercepted relay: interception turns the compressed-relay shortcut off, so
    ///     the trailing upload is drained by the session-path DATA handler rather than the relay's own.
    ///     Both paths must consume the tail and leave the client's stream unreset.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public Task OriginEarlyAnswerThenRst_NoError_Intercepted_TrailingUploadDrainedWithoutReset() =>
        AssertEarlyAnswerRstDrainsTrailingUploadAsync(Http2ErrorCode.NoError, interception: true);

    /// <summary>STREAM_CLOSED is the third benign post-response reset code, on the intercepted relay.</summary>
    [TestMethod]
    [Timeout(60_000)]
    public Task OriginEarlyAnswerThenRst_StreamClosed_Intercepted_TrailingUploadDrainedWithoutReset() =>
        AssertEarlyAnswerRstDrainsTrailingUploadAsync(Http2ErrorCode.StreamClosed, interception: true);

    private static async Task AssertEarlyAnswerRstDrainsTrailingUploadAsync(Http2ErrorCode resetCode,
        bool interception)
    {
        const string replyBody = "early-answer-body";
        const int uploadBytes = 8192;
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                Http2RawFrame.Frame frame;
                try
                {
                    frame = await conn.ReadFrameAsync();
                }
                catch (Exception)
                {
                    // The exchange (or the whole connection) ended.
                    return;
                }

                if (frame.Type != Http2FrameType.Headers ||
                    (frame.Flags & Http2FrameFlag.EndHeaders) == 0)
                    continue;

                var headers = conn.DecodeHeaders(frame.Payload);
                var hasUpload = headers.Any(h =>
                    h.Name.Equals("content-length", StringComparison.OrdinalIgnoreCase));

                var payload = Encoding.UTF8.GetBytes(replyBody);
                var resp = conn.EncodeHeaders(
                    [(":status", "200"), ("content-length", payload.Length.ToString())], []);
                await conn.WriteHeaderBlockAsync(frame.StreamId, resp, endStream: false);
                await conn.WriteFrameAsync(Http2FrameType.Data, frame.StreamId,
                    Http2FrameFlag.EndStream, payload);

                if (!hasUpload)
                    continue;

                // Early-response shape: the origin answered before the body finished, so reset the
                // unread upload. That reset is what used to tear the proxy's stream shell down.
                var rst = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(rst, (int)resetCode);
                await conn.WriteFrameAsync(Http2FrameType.RstStream, frame.StreamId, (Http2FrameFlag)0, rst);
            }
        });

        using var suite = new TestSuite(sharedServer);
        var proxy = suite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttpInterception = interception;

        var uri = new Uri(origin.Url);
        using var raw = await Http2RawClient.ConnectAsync(proxy.ProxyEndPoints[0].Port, uri.Host, uri.Port);
        using var pump = new FramePump(raw.Connection);

        var block = raw.Connection.EncodeHeaders(
            [(":method", "POST"), (":scheme", "https"),
             (":authority", $"{uri.Host}:{uri.Port}"), (":path", "/early"),
             ("content-length", (uploadBytes * 4).ToString())],
            []);
        await raw.Connection.WriteHeaderBlockAsync(1, block, endStream: false);

        // The upload outlives the origin's answer: DATA frames keep arriving with no END_STREAM yet.
        for (var i = 0; i < 3; i++)
            await raw.Connection.WriteFrameAsync(Http2FrameType.Data, 1, (Http2FrameFlag)0, new byte[uploadBytes]);

        // Let the origin's body END_STREAM + RST land on the frame loop before the tail is sent.
        await Task.Delay(750);

        // The tail: still no END_STREAM, so the stream must stay open and drain without a reset.
        await raw.Connection.WriteFrameAsync(Http2FrameType.Data, 1, (Http2FrameFlag)0, new byte[uploadBytes]);

        // Only now does the client half-close. This is the single close the stream gets. The declared
        // content-length is already satisfied, so the terminator carries no body bytes.
        await raw.Connection.WriteFrameAsync(Http2FrameType.Data, 1, Http2FrameFlag.EndStream,
            Array.Empty<byte>());

        var (body, resets) = await DrainUntilQuietAsync(pump, 1,
            quietFor: TimeSpan.FromSeconds(2), overall: TimeSpan.FromSeconds(15));
        CollectionAssert.AreEqual(Array.Empty<Http2ErrorCode>(), resets,
            $"A benign origin reset after an early answer must not reach the client " +
            $"(code {resetCode}, interception {interception}).");
        Assert.AreEqual(replyBody, body,
            "The client must still receive the full early response body.");

        // The connection survives: a reset leaked onto it would refuse or fail this next stream too.
        var followUp = raw.Connection.EncodeHeaders(
            [(":method", "GET"), (":scheme", "https"),
             (":authority", $"{uri.Host}:{uri.Port}"), (":path", "/after")],
            []);
        await raw.Connection.WriteHeaderBlockAsync(3, followUp, endStream: true);
        var (followUpBody, followUpResets) = await DrainUntilQuietAsync(pump, 3,
            quietFor: TimeSpan.FromSeconds(2), overall: TimeSpan.FromSeconds(15));
        CollectionAssert.AreEqual(Array.Empty<Http2ErrorCode>(), followUpResets);
        Assert.AreEqual(replyBody, followUpBody);
    }

    /// <summary>
    ///     Guard against over-draining: DATA for a stream that is genuinely closed (both halves ended)
    ///     must still be rejected with <c>RST_STREAM(STREAM_CLOSED)</c>. The early-response drain is
    ///     scoped to a still-open client upload, not to every closed stream id.
    /// </summary>
    [TestMethod]
    [Timeout(30_000)]
    public async Task Data_AfterBothHalvesClosed_StillRstStreamClosed()
    {
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                var (streamId, _, _) = await conn.ReadRequestAsync();
                var resp = conn.EncodeHeaders([(":status", "204")], []);
                await conn.WriteHeaderBlockAsync(streamId, resp, endStream: true);
            }
        });

        using var suite = new TestSuite(sharedServer);
        var proxy = suite.GetProxy();
        proxy.EnableHttp2 = true;
        proxy.EnableHttpInterception = false;

        var uri = new Uri(origin.Url);
        using var raw = await Http2RawClient.ConnectAsync(proxy.ProxyEndPoints[0].Port, uri.Host, uri.Port);
        using var pump = new FramePump(raw.Connection);

        // A bodiless GET closes both halves as soon as the origin answers.
        var block = raw.Connection.EncodeHeaders(
            [(":method", "GET"), (":scheme", "https"),
             (":authority", $"{uri.Host}:{uri.Port}"), (":path", "/closed")],
            []);
        await raw.Connection.WriteHeaderBlockAsync(1, block, endStream: true);

        // Wait for the response half to end, which closes the stream once the origin's END_STREAM lands.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        var responseEnded = false;
        while (!responseEnded && DateTime.UtcNow < deadline)
        {
            var frame = await pump.NextAsync(deadline - DateTime.UtcNow);
            if (frame is not { } next)
                break;

            responseEnded = next.StreamId == 1
                && next.Type is Http2FrameType.Headers or Http2FrameType.Data
                && (next.Flags & Http2FrameFlag.EndStream) != 0;
        }

        Assert.IsTrue(responseEnded, "The 204 response must close the stream before the late DATA is sent.");

        await raw.Connection.WriteFrameAsync(
            Http2FrameType.Data, 1, Http2FrameFlag.EndStream, Encoding.ASCII.GetBytes("late"));

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var frame = await pump.NextAsync(deadline - DateTime.UtcNow);
            if (frame is not { } next)
                break;

            if (next.Type == Http2FrameType.GoAway)
                Assert.Fail("DATA on a closed stream must be a stream error, not a connection error.");
            if (next.Type == Http2FrameType.RstStream && next.StreamId == 1)
            {
                Assert.AreEqual((int)Http2ErrorCode.StreamClosed,
                    BinaryPrimitives.ReadInt32BigEndian(next.Payload.AsSpan(0, 4)));
                return;
            }
        }

        Assert.Fail("Expected RST_STREAM(STREAM_CLOSED) for DATA on a fully closed stream.");
    }

    /// <summary>
    ///     A client that half-closes an abandoned upload with a trailer block instead of a DATA
    ///     END_STREAM must also be drained, not forwarded: the origin leg for the stream is already
    ///     released, so writing the trailer HEADERS on its old wire id would be a protocol violation.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginEarlyAnswerThenRst_TrailerEndStream_DrainedWithoutReset()
    {
        const string replyBody = "early-answer-body";
        using var origin = new Http2RawOriginServer(TestCertificateAuthority.ServerCertificate);
        origin.HandleConnection(async conn =>
        {
            await conn.SendInitialSettingsAsync();
            while (true)
            {
                Http2RawFrame.Frame frame;
                try
                {
                    frame = await conn.ReadFrameAsync();
                }
                catch (Exception)
                {
                    return;
                }

                if (frame.Type != Http2FrameType.Headers ||
                    (frame.Flags & Http2FrameFlag.EndHeaders) == 0)
                    continue;

                var headers = conn.DecodeHeaders(frame.Payload);
                var hasUpload = headers.Any(h =>
                    h.Name.Equals("content-length", StringComparison.OrdinalIgnoreCase));

                var payload = Encoding.UTF8.GetBytes(replyBody);
                var resp = conn.EncodeHeaders(
                    [(":status", "200"), ("content-length", payload.Length.ToString())], []);
                await conn.WriteHeaderBlockAsync(frame.StreamId, resp, endStream: false);
                await conn.WriteFrameAsync(Http2FrameType.Data, frame.StreamId,
                    Http2FrameFlag.EndStream, payload);

                if (!hasUpload)
                    continue;

                var rst = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(rst, (int)Http2ErrorCode.NoError);
                await conn.WriteFrameAsync(Http2FrameType.RstStream, frame.StreamId, (Http2FrameFlag)0, rst);
            }
        });

        using var suite = new TestSuite(sharedServer);
        var proxy = suite.GetProxy();
        proxy.EnableHttp2 = true;
        // The trailer block has to reach the header-block dispatcher for this gate: interception on
        // takes the decoded session path, whereas interception off relays HEADERS verbatim and never
        // decodes the trailer at all.
        proxy.EnableHttpInterception = true;

        var uri = new Uri(origin.Url);
        using var raw = await Http2RawClient.ConnectAsync(proxy.ProxyEndPoints[0].Port, uri.Host, uri.Port);
        using var pump = new FramePump(raw.Connection);

        var block = raw.Connection.EncodeHeaders(
            [(":method", "POST"), (":scheme", "https"),
             (":authority", $"{uri.Host}:{uri.Port}"), (":path", "/early-trailers"),
             ("content-length", "24576")],
            []);
        await raw.Connection.WriteHeaderBlockAsync(1, block, endStream: false);

        for (var i = 0; i < 3; i++)
            await raw.Connection.WriteFrameAsync(Http2FrameType.Data, 1, (Http2FrameFlag)0, new byte[8192]);

        await Task.Delay(750);

        // Half-close with a trailer block: the only close this stream gets, and it must not be
        // forwarded onto the released origin leg.
        var trailers = raw.Connection.EncodeHeaders([], [("x-trailer", "done")]);
        await raw.Connection.WriteHeaderBlockAsync(1, trailers, endStream: true);

        var (body, resets) = await DrainUntilQuietAsync(pump, 1,
            quietFor: TimeSpan.FromSeconds(2), overall: TimeSpan.FromSeconds(15));
        CollectionAssert.AreEqual(Array.Empty<Http2ErrorCode>(), resets,
            "A trailer-terminated abandoned upload must not be reset.");
        Assert.AreEqual(replyBody, body);
    }
}
