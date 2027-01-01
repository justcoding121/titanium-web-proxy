using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Middleware;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using Encoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class H2H1FastPathTests
{
    [TestMethod]
    public async Task Reader_IndexesStatus200_AndLowercasesLiteralHeaders()
    {
        var read = await ReadAsync(
            "HTTP/1.1 200 OK\r\nContent-Type: Text/Plain\r\nX-Mixed: AbC\r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(read.Ok, read.Error);
        Assert.AreEqual(200, read.StatusCode);
        Assert.AreEqual(0x88, read.Hpack![0]);
        var headers = Decode(read);
        Assert.AreEqual("200", Value(headers, ":status"));
        Assert.AreEqual("Text/Plain", Value(headers, "content-type"));
        Assert.AreEqual("AbC", Value(headers, "x-mixed"));
        Assert.IsFalse(ContainsName(headers, "Content-Type"));
        H2H1HpackResponseReader.ReturnHpack(read);
    }

    [TestMethod]
    public async Task Reader_StripsForbiddenHeaders_AndKeepsTrailerTe()
    {
        var read = await ReadAsync(
            "HTTP/1.1 204 No Content\r\nConnection: close\r\nKeep-Alive: timeout=5\r\n" +
            "Proxy-Connection: keep-alive\r\nUpgrade: websocket\r\nTE: trailers\r\n\r\n");
        Assert.IsTrue(read.Ok, read.Error);
        Assert.IsTrue(read.ConnectionClose);
        Assert.AreEqual("trailers", Value(Decode(read), "te"));
        var headers = Decode(read);
        Assert.IsFalse(ContainsName(headers, "connection"));
        Assert.IsFalse(ContainsName(headers, "keep-alive"));
        Assert.IsFalse(ContainsName(headers, "proxy-connection"));
        Assert.IsFalse(ContainsName(headers, "upgrade"));
        H2H1HpackResponseReader.ReturnHpack(read);
    }

    [TestMethod]
    public async Task Reader_TeTrailers_IsEncoded_InvalidTe_IsRejected()
    {
        var ok = await ReadAsync("HTTP/1.1 200 OK\r\nTE: trailers\r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(ok.Ok, ok.Error);
        Assert.AreEqual("trailers", Value(Decode(ok), "te"));
        H2H1HpackResponseReader.ReturnHpack(ok);

        var bad = await ReadAsync("HTTP/1.1 200 OK\r\nTE: gzip\r\nContent-Length: 0\r\n\r\n");
        Assert.IsFalse(bad.Ok);
        Assert.IsTrue(bad.FramingError);
    }

    [TestMethod]
    public async Task Reader_ConnectionClose_IsRecordedAndStripped()
    {
        var read = await ReadAsync(
            "HTTP/1.1 200 OK\r\nConnection: close\r\nKeep-Alive: timeout=1\r\n" +
            "Proxy-Connection: keep-alive\r\nUpgrade: h2c\r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(read.Ok, read.Error);
        Assert.IsTrue(read.ConnectionClose);
        var headers = Decode(read);
        Assert.IsFalse(ContainsName(headers, "connection"));
        Assert.IsFalse(ContainsName(headers, "keep-alive"));
        Assert.IsFalse(ContainsName(headers, "proxy-connection"));
        Assert.IsFalse(ContainsName(headers, "upgrade"));
        H2H1HpackResponseReader.ReturnHpack(read);
    }

    [TestMethod]
    public async Task Reader_RejectsBareLf_ObsFold_AndConflictingContentLength()
    {
        var bare = await ReadAsync("HTTP/1.1 200 OK\nContent-Length: 0\n\n");
        Assert.IsTrue(bare.FramingError);
        Assert.IsTrue(bare.Error!.Contains("bare LF", StringComparison.Ordinal));

        var fold = await ReadAsync("HTTP/1.1 200 OK\r\nX-Fold: one\r\n two\r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(fold.FramingError);

        var clash = await ReadAsync("HTTP/1.1 200 OK\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\n");
        Assert.IsTrue(clash.FramingError);

        var same = await ReadAsync("HTTP/1.1 200 OK\r\nContent-Length: 1\r\nContent-Length: 1\r\n\r\n");
        Assert.IsTrue(same.FramingError);

        var mixed = await ReadAsync("HTTP/1.1 200 OK\r\nContent-Length: 1\r\nTransfer-Encoding: chunked\r\n\r\n");
        Assert.IsTrue(mixed.FramingError);
    }

    [TestMethod]
    public async Task Reader_SplitPacket_ReassemblesStatusAndHeaders()
    {
        var read = await ReadAsync("HTTP/1.1 201 Created\r\nLocation: /a\r\nContent-Length: 0\r\n\r\n", slice: 3);
        Assert.IsTrue(read.Ok, read.Error);
        Assert.AreEqual(201, read.StatusCode);
        Assert.AreEqual("/a", Value(Decode(read), "location"));
        H2H1HpackResponseReader.ReturnHpack(read);
    }

    [TestMethod]
    public async Task Reader_Interim_Chunked_AndHeadlessStatuses()
    {
        var interim = await ReadAsync("HTTP/1.1 103 Early Hints\r\nLink: </a>; rel=preload\r\n\r\n");
        Assert.IsTrue(interim.Ok, interim.Error);
        Assert.IsTrue(interim.IsInterim);
        Assert.AreEqual(103, interim.StatusCode);
        H2H1HpackResponseReader.ReturnHpack(interim);

        var chunked = await ReadAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");
        Assert.IsTrue(chunked.Ok, chunked.Error);
        Assert.IsTrue(chunked.IsChunked);
        Assert.AreEqual(-1, chunked.ContentLength);
        var decoded = Decode(chunked);
        Assert.IsFalse(ContainsName(decoded, "transfer-encoding"));
        H2H1HpackResponseReader.ReturnHpack(chunked);

        var noBody = await ReadAsync("HTTP/1.1 304 Not Modified\r\nETag: \"a\"\r\n\r\n");
        Assert.IsTrue(noBody.Ok, noBody.Error);
        Assert.AreEqual(304, noBody.StatusCode);
        Assert.AreEqual(-1, noBody.ContentLength);
        H2H1HpackResponseReader.ReturnHpack(noBody);
    }

    [TestMethod]
    public async Task Reader_CapturesCoalescedBody_AndAppliesResponsePatch()
    {
        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TrySet("X-Mark", "yes"));
        Assert.IsTrue(patch.TryRemove("X-Drop"));
        var bytes = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nX-Drop: no\r\n\r\nbody");
        await using var stream = new HttpStream(new ProxyServer(), new MemoryStream(bytes),
            new DefaultBufferPool(), CancellationToken.None);
        var read = await H2H1HpackResponseReader.ReadHeadersAsync(stream, patch, CancellationToken.None);
        Assert.IsTrue(read.Ok, read.Error);
        var headers = Decode(read);
        Assert.AreEqual("yes", Value(headers, "x-mark"));
        Assert.IsFalse(ContainsName(headers, "x-drop"));
        var body = await H2H1HpackResponseReader.CaptureKnownBodyAsync(stream, 4, CancellationToken.None);
        Assert.IsTrue(body.Complete);
        Assert.AreEqual("body", Encoding.ASCII.GetString(body.Buffer!, 0, body.Length));
        H2H1HpackResponseReader.ReturnHpack(read);
        H2H1HpackResponseReader.ReturnBody(body);
    }

    [TestMethod]
    public void StaleRetry_IsIdempotentMethodsOnly()
    {
        Assert.IsTrue(H2H1SessionlessFastPath.AllowsStaleRetry("GET"));
        Assert.IsTrue(H2H1SessionlessFastPath.AllowsStaleRetry("HEAD"));
        Assert.IsTrue(H2H1SessionlessFastPath.AllowsStaleRetry("DELETE"));
        Assert.IsTrue(H2H1SessionlessFastPath.AllowsStaleRetry("OPTIONS"));
        Assert.IsFalse(H2H1SessionlessFastPath.AllowsStaleRetry("POST"));
        Assert.IsFalse(H2H1SessionlessFastPath.AllowsStaleRetry("PUT"));
    }

    [TestMethod]
    public void Eligibility_RequiresTransparentForward_AndNoSessionPolicy()
    {
        var server = new ProxyServer();
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 9,
            ForwardCleartext = true,
        };
        Assert.IsTrue(H2H1SessionlessFastPath.ConnectionEligible(server, endPoint));

        server.BeforeRequest += (_, _) => Task.CompletedTask;
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(server, endPoint));

        var plain = new ProxyServer();
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(plain, new ExplicitProxyEndPoint(IPAddress.Loopback, 0, true)));
    }

    [TestMethod]
    public async Task Reader_RejectsMalformedFraming_AndEncodesEdits()
    {
        Assert.IsTrue((await ReadAsync("\r\n\r\n")).FramingError);
        Assert.IsTrue((await ReadAsync("HTTP/2.0 200 OK\r\n\r\n")).Error!.Contains("HTTP/1.0", StringComparison.Ordinal));
        Assert.IsTrue((await ReadAsync("HTTP/1.1 ABC OK\r\n\r\n")).Error!.Contains("three digits", StringComparison.Ordinal));
        Assert.IsTrue((await ReadAsync("HTTP/1.1 200OK\r\n\r\n")).Error!.Contains("reason separator", StringComparison.Ordinal));
        Assert.IsTrue((await ReadAsync("HTTP/1.1 099 OK\r\n\r\n")).Error!.Contains("below 100", StringComparison.Ordinal));
        Assert.IsTrue((await ReadAsync("HTTP/1.1 200 OK\r\nNoColon\r\n\r\n")).Error!.Contains("no name", StringComparison.Ordinal));
        Assert.IsTrue((await ReadAsync("HTTP/1.1 200 OK\r\nBad Name: x\r\n\r\n")).Error!.Contains("not a token", StringComparison.Ordinal));
        Assert.IsTrue((await ReadAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip\r\n\r\n")).Error!.Contains("not chunked", StringComparison.Ordinal));
        Assert.IsTrue((await ReadAsync("HTTP/1.1 200 OK\r\nTE: TRAILERZ\r\n\r\n")).FramingError);

        var kept = await ReadAsync(
            "HTTP/1.1 206 Partial Content\r\nConnection: keep-alive, CLOSE\r\nTE: trailers, trailers\r\n" +
            "Age: 3\r\nCache-Control: no-cache\r\nContent-Encoding: gzip\r\nDate: now\r\nETag: \"e\"\r\n" +
            "Expires: soon\r\nLast-Modified: then\r\nLink: </a>\r\nServer: twp\r\nSet-Cookie: a=b\r\n" +
            "Vary: accept\r\nX-Pad: " + new string('v', 300) + " \r\nContent-Length: 0\r\n\r\n");
        Assert.IsTrue(kept.Ok, kept.Error);
        Assert.IsTrue(kept.ConnectionClose);
        Assert.AreEqual(206, kept.StatusCode);
        Assert.AreEqual("trailers", Value(Decode(kept), "te"));
        Assert.IsTrue(Value(Decode(kept), "x-pad").EndsWith('v'));
        H2H1HpackResponseReader.ReturnHpack(kept);

        var patch = default(HeaderWirePatch);
        Assert.IsTrue(patch.TrySet("X-Old", "new"));
        Assert.IsTrue(patch.TrySet("X-Empty", ""));
        Assert.IsTrue(patch.TryAppend("X-Add", "more"));
        var edited = await ReadAsync(
            "HTTP/1.1 200 OK\r\nX-Empty: z\r\nX-Old: old\r\nX-Add: base\r\nContent-Length: 0\r\n\r\n", patch);
        Assert.IsTrue(edited.Ok, edited.Error);
        var headers = Decode(edited);
        Assert.AreEqual("new", Value(headers, "x-old"));
        Assert.IsFalse(ContainsName(headers, "x-empty"));
        Assert.IsTrue(headers.Exists(static h => h.Name == "x-add" && h.Value == "base"));
        Assert.IsTrue(headers.Exists(static h => h.Name == "x-add" && h.Value == "more"));
        H2H1HpackResponseReader.ReturnHpack(edited);

        var window = new string('H', 9000);
        var overflow = await ReadAsync(window);
        Assert.IsTrue(overflow.FramingError);
        Assert.IsTrue(overflow.Error!.Contains("did not fit", StringComparison.Ordinal));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using var stream = new HttpStream(new ProxyServer(), new MemoryStream("HTTP/1.1 200"u8.ToArray()),
            new DefaultBufferPool(), CancellationToken.None);
        var stopped = await H2H1HpackResponseReader.ReadHeadersAsync(stream, default, cancelled.Token);
        Assert.IsTrue(stopped.Cancelled);

        var empty = await H2H1HpackResponseReader.CaptureKnownBodyAsync(stream, 0, CancellationToken.None);
        Assert.IsTrue(empty.Complete);
        Assert.AreEqual(0, empty.Length);
        var rejected = await H2H1HpackResponseReader.CaptureKnownBodyAsync(stream, -1, CancellationToken.None);
        Assert.IsFalse(rejected.Complete);
        var tooBig = await H2H1HpackResponseReader.CaptureKnownBodyAsync(stream, 65537, CancellationToken.None);
        Assert.IsFalse(tooBig.Complete);

        await using var shortBody = new HttpStream(new ProxyServer(), new MemoryStream("ab"u8.ToArray()),
            new DefaultBufferPool(), CancellationToken.None);
        var cut = await H2H1HpackResponseReader.CaptureKnownBodyAsync(shortBody, 8, CancellationToken.None);
        Assert.IsFalse(cut.Complete);
    }

    [TestMethod]
    public async Task OpenStream_WritesHttp11ChunksAndClearsOnEnd()
    {
        var streamed = H2H1InboundBody.OpenStream();
        var wire = new MemoryStream();
        var pumping = streamed.WriteChunksAsync(wire, CancellationToken.None);
        Assert.IsTrue(streamed.TryAppend("abcd"u8, false));
        Assert.IsTrue(streamed.TryAppend("ef"u8, true));
        Assert.AreEqual(6, await pumping);
        Assert.AreEqual("4\r\nabcd\r\n2\r\nef\r\n0\r\n\r\n", Encoding.ASCII.GetString(wire.ToArray()));
        streamed.Return();
    }

    [TestMethod]
    public async Task OpenStream_WritesAQueuedEndChunkAndTheTrailerWhenCancelled()
    {
        var streamed = H2H1InboundBody.OpenStream();
        var wire = new MemoryStream();
        Assert.IsTrue(streamed.TryAppend("ab"u8, true));
        var queued = await streamed.WriteQueuedAsync(wire, CancellationToken.None);
        Assert.IsTrue(queued.Ended);
        Assert.AreEqual(2, queued.Bytes);

        var rest = H2H1InboundBody.OpenStream();
        var sink = new MemoryStream();
        var pumping = rest.WriteChunksAsync(sink, CancellationToken.None);
        Assert.IsTrue(rest.TryAppend("cd"u8, false));
        rest.Cancel();
        Assert.IsTrue(await pumping > 0);
        rest.Return();
    }

    [TestMethod]
    public void OpenStream_ReturnDrainsEveryQueuedChunkAndNineFramesFit()
    {
        var streamed = H2H1InboundBody.OpenStream();
        var frame = new byte[8 * 1024];
        for (var i = 0; i < 8; i++)
            Assert.IsTrue(streamed.TryAppend(frame, false), "frame " + i);
        Assert.IsTrue(streamed.TryAppend(ReadOnlySpan<byte>.Empty, true));
        streamed.Return();
        Assert.IsFalse(streamed.TryAppend(new byte[] { 1 }, true));

        var cancelled = H2H1InboundBody.OpenStream();
        Assert.IsTrue(cancelled.TryAppend(frame, false));
        Assert.IsTrue(cancelled.TryAppend(ReadOnlySpan<byte>.Empty, true));
        cancelled.Cancel();
        cancelled.Return();
        Assert.IsFalse(cancelled.TryAppend(new byte[] { 1 }, true));

        var state = new Http2StreamState(3);
        state.EnableResponseDataCompressedRelay();
        Assert.IsFalse(state.ResponseHeadersForwarded);
        Assert.IsFalse(Http2Helper.AbsorbOriginResetAfterResponse(state, endStreamInFlight: false));
        state.NoteResponseHeadersQueued();
        Assert.IsTrue(state.ResponseHeadersForwarded);
        Assert.IsFalse(Http2Helper.AbsorbOriginResetAfterResponse(state, endStreamInFlight: false));
        state.ResponseClosed = true;
        Assert.IsTrue(Http2Helper.AbsorbOriginResetAfterResponse(state, endStreamInFlight: false));
        state.ResponseClosed = false;
        Assert.IsTrue(Http2Helper.AbsorbOriginResetAfterResponse(state, endStreamInFlight: true));

        var deferred = new Http2DeferredOutboundData();
        var rented = ArrayPool<byte>.Shared.Rent(4);
        Assert.IsTrue(deferred.TryEnqueue(7, rented, 0, 4, endStream: false));
        Assert.IsFalse(deferred.HasEndStreamInFlight(7));
        var end = ArrayPool<byte>.Shared.Rent(1);
        Assert.IsTrue(deferred.TryEnqueue(7, end, 0, 0, endStream: true));
        Assert.IsTrue(deferred.HasEndStreamInFlight(7));
        deferred.CancelStream(7);

        using var cancel = new CancellationTokenSource();
        var connection = new Http2ConnectionState(1, cancel);
        Assert.IsFalse(Http2Helper.TrailingDataAfterClientReset(connection, isClient: true, streamId: 7));
        connection.NoteClientReset(7);
        Assert.IsTrue(Http2Helper.TrailingDataAfterClientReset(connection, isClient: true, streamId: 7));
        Assert.IsFalse(Http2Helper.TrailingDataAfterClientReset(connection, isClient: false, streamId: 7));
        connection.NoteClientReset(0);
        Assert.IsFalse(connection.WasClientReset(0));
        Assert.IsFalse(connection.WasClientReset(-1));
    }

    /// <summary>
    ///     The request half is dead only once the client closed it or the origin abandoned the upload.
    ///     Keeping these apart is what stops an absorbed origin reset from making <c>IsClosed</c> true
    ///     while the client is still uploading (see <c>Http2StreamState.UploadAbandoned</c>).
    /// </summary>
    [TestMethod]
    public void RequestHalfIsDead_TracksClientCloseAndAbandonedUpload()
    {
        var state = new Http2StreamState(5);
        state.EnableResponseDataCompressedRelay();
        Assert.IsFalse(Http2Helper.RequestHalfIsDead(state));

        // An abandoned upload is not a closed request half: the shell must stay registered.
        state.UploadAbandoned = true;
        Assert.IsTrue(Http2Helper.RequestHalfIsDead(state));
        Assert.IsFalse(state.RequestClosed);
        Assert.IsFalse(state.IsClosed, "an abandoned upload must not read as a fully closed stream");

        state.RequestClosed = true;
        Assert.IsFalse(state.IsClosed, "the response half is still open here");
        state.ResponseClosed = true;
        Assert.IsTrue(state.IsClosed);
        Assert.IsTrue(Http2Helper.RequestHalfIsDead(state));

        // A fresh stream starts with no abandoned-upload marker (pooled shells are reused).
        var fresh = new Http2StreamState(9);
        Assert.IsFalse(fresh.UploadAbandoned);

        // Pooled shells must not carry the marker into the next request.
        state.PrepareForPool();
        Assert.IsFalse(state.UploadAbandoned);
    }

    /// <summary>
    ///     The client's own END_STREAM is the only close an abandoned upload gets, so it must report
    ///     exactly once that the stream is ready to finalize.
    /// </summary>
    [TestMethod]
    public void CloseOnClientEndStream_FinalizesOnlyWhenTheResponseHalfIsDone()
    {
        var state = new Http2StreamState(11);
        state.EnableResponseDataCompressedRelay();
        state.UploadAbandoned = true;

        // Response half still draining: the client's END_STREAM must not finalize yet.
        Assert.IsFalse(Http2Helper.CloseOnClientEndStream(state));
        Assert.IsTrue(state.RequestClosed);
        Assert.IsFalse(state.IsClosed);

        var closed = new Http2StreamState(13);
        closed.EnableResponseDataCompressedRelay();
        closed.UploadAbandoned = true;
        closed.ResponseClosed = true;
        Assert.IsTrue(Http2Helper.CloseOnClientEndStream(closed));
        Assert.IsTrue(closed.IsClosed);
    }

    [TestMethod]
    public async Task OpenStream_WritesNineFramesIncludingTheEmptyEndStream()
    {
        var streamed = H2H1InboundBody.OpenStream();
        var frame = new byte[8 * 1024];
        frame[0] = 0x61;
        var wire = new MemoryStream();
        var pumping = streamed.WriteChunksAsync(wire, CancellationToken.None);
        for (var i = 0; i < 8; i++)
            Assert.IsTrue(streamed.TryAppend(frame, false));
        Assert.IsTrue(streamed.TryAppend(ReadOnlySpan<byte>.Empty, true));
        Assert.AreEqual(8 * 8192, await pumping);
        var text = Encoding.ASCII.GetString(wire.ToArray());
        Assert.IsTrue(text.StartsWith("2000\r\na", StringComparison.Ordinal));
        Assert.IsTrue(text.EndsWith("0\r\n\r\n", StringComparison.Ordinal));
        streamed.Return();
    }

    [TestMethod]
    public async Task OpenStream_GrantsStreamCreditWhenTheChannelCompletes()
    {
        var streamed = H2H1InboundBody.OpenStream();
        var grants = 0;
        streamed.CreditStreamId = 9;
        streamed.DeferredStreamCredit = (_, bytes, end) =>
        {
            if (end && bytes == 0)
                grants++;
            return default;
        };
        var writing = streamed.WriteChunksAsync(Stream.Null, CancellationToken.None);
        streamed.Return();
        await writing;
        Assert.AreEqual(1, grants);
    }

    /// <summary>
    ///     Upload credit is granted per batch while the origin is flushed only every third pump batch: the
    ///     client is never held back by the flush cadence, and the origin still sees far fewer flushes than
    ///     batches.
    /// </summary>
    [TestMethod]
    public async Task WriteChunks_GrantsCreditPerBatchButFlushesLessOften()
    {
        var streamed = H2H1InboundBody.OpenStream();
        var sink = new FlushCountingStream();
        var grants = new List<(int Bytes, bool End)>();
        streamed.CreditStreamId = 11;
        streamed.DeferredStreamCredit = (_, bytes, end) =>
        {
            lock (grants)
                grants.Add((bytes, end));
            return default;
        };

        const int piece = 32 * 1024;
        var frame = new byte[piece];
        var pumping = streamed.WriteChunksAsync(sink, CancellationToken.None);
        for (var i = 0; i < 6; i++)
            Assert.IsTrue(streamed.TryAppend(frame, false), "append " + i);
        Assert.IsTrue(streamed.TryAppend(ReadOnlySpan<byte>.Empty, true));

        Assert.AreEqual(6 * piece, await pumping);

        int grantCount;
        int grantedBytes;
        bool sawEnd;
        lock (grants)
        {
            grantCount = grants.Count;
            grantedBytes = 0;
            sawEnd = false;
            foreach (var grant in grants)
            {
                grantedBytes += grant.Bytes;
                sawEnd |= grant.End;
            }
        }

        // Credit is granted per written batch, never accumulated until the flush.
        Assert.IsTrue(grantCount >= 3, "each written batch grants its own credit, got " + grantCount);
        Assert.AreEqual(6 * piece, grantedBytes,
            "the granted credit covers exactly the payload that reached the origin");
        Assert.IsTrue(sawEnd, "the batch carrying the terminal chunk grants its credit with end set");

        // The flush cadence is three batches, so a 192 KiB upload flushes fewer times than it writes.
        Assert.IsTrue(sink.FlushCount < grantCount,
            "flushes (" + sink.FlushCount + ") must be fewer than batches (" + grantCount +
            "): credit is granted per batch, the flush is not");
        Assert.IsTrue(sink.FlushCount >= 1, "the terminal flush always happens");

        streamed.Return();
    }

    private sealed class FlushCountingStream : Stream
    {
        public int FlushCount { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override void Flush() => FlushCount++;

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCount++;
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) => default;
    }

    [TestMethod]
    public async Task OpenStream_ReturnsRentedBuffersWhenTheChunkWriteFails()
    {
        var streamed = H2H1InboundBody.OpenStream();
        Assert.IsTrue(streamed.TryAppend("ab"u8, false));
        Assert.IsTrue(streamed.TryAppend("cd"u8, false));
        await Assert.ThrowsExactlyAsync<IOException>(
            async () => await streamed.WriteChunksAsync(new ThrowingWriteStream(), CancellationToken.None).ConfigureAwait(false));
        streamed.Cancel();
        Assert.IsFalse(streamed.TryAppend("ef"u8, true));
        streamed.Return();
    }

    [TestMethod]
    public async Task DeclaredStream_ForwardsEachBatchBeforeTheBodyEnds()
    {
        var body = H2H1InboundBody.OpenDeclaredStream(8);
        Assert.IsTrue(body.IsStreaming);
        Assert.IsFalse(body.IsChunked);
        var credits = new List<(int Id, int Bytes, bool Ended)>();
        body.CreditStreamId = 7;
        body.DeferredStreamCredit = (id, bytes, ended) =>
        {
            credits.Add((id, bytes, ended));
            return default;
        };
        var sink = new RecordingStream();
        var pumping = body.WriteRawAsync(sink, CancellationToken.None);
        Assert.IsTrue(body.TryAppend("abcd"u8, false));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Lengths.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.AreEqual(1, sink.Lengths.Count);
        Assert.AreEqual(4, sink.Lengths[0]);
        Assert.AreEqual("abcd", Encoding.ASCII.GetString(sink.ToArray()));
        Assert.IsFalse(pumping.IsCompleted, "the pump must forward the first batch before the body ends");
        Assert.AreEqual(1, credits.Count);
        Assert.AreEqual((7, 4, false), credits[0]);
        Assert.IsTrue(body.TryAppend("efgh"u8, true));
        Assert.AreEqual(8, await pumping.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual("abcdefgh", Encoding.ASCII.GetString(sink.ToArray()));
        Assert.AreEqual(2, credits.Count);
        Assert.AreEqual((7, 4, true), credits[1]);
        body.Return();
    }

    [TestMethod]
    public async Task DeclaredStream_WriteFailureCancelsTheRing()
    {
        var body = H2H1InboundBody.OpenDeclaredStream(4);
        Assert.IsTrue(body.TryAppend("abcd"u8, true));
        await Assert.ThrowsExactlyAsync<IOException>(
            async () => await body.WriteRawAsync(new ThrowingWriteStream(), CancellationToken.None).ConfigureAwait(false));
        Assert.IsFalse(body.TryAppend(ReadOnlySpan<byte>.Empty, false));
        body.Return();
    }

    [TestMethod]
    public async Task DeclaredStream_ReturnWhilePumpingReleasesTheRing()
    {
        var body = H2H1InboundBody.OpenDeclaredStream(8);
        var sink = new RecordingStream();
        var pumping = body.WriteRawAsync(sink, CancellationToken.None);
        Assert.IsTrue(body.TryAppend("abcd"u8, false));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Lengths.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        body.Return();
        await Assert.ThrowsExactlyAsync<IOException>(
            async () => await pumping.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
    }

    [TestMethod]
    public void DeclaredStream_RefusesWhenTheRingIsFull()
    {
        var body = H2H1InboundBody.OpenDeclaredStream(H2H1InboundRing.MaxUnreadBytes + 1);
        var chunk = new byte[60 * 1024];
        var accepted = 0;
        while (body.TryAppend(chunk, false))
        {
            accepted++;
            Assert.IsTrue(accepted < 200, "the declared stream should refuse well before 200 chunks");
        }

        Assert.IsTrue(accepted > 0, "the declared stream should accept at least one chunk");
        body.Cancel();
        body.Return();
    }

    [TestMethod]
    public void DeclaredStream_RejectsOverflowAndShortEndStream()
    {
        var body = H2H1InboundBody.OpenDeclaredStream(4);
        Assert.IsTrue(body.TryAppend("ab"u8, false));
        Assert.IsFalse(body.TryAppend("cdef"u8, false));
        Assert.IsFalse(body.TryAppend("c"u8, true));
        Assert.IsTrue(body.TryAppend("cd"u8, true));
        body.Return();
    }


    [TestMethod]
    public async Task DeclaredStream_ZeroLengthEndStreamFrame_DoesNotHang()
    {
        var body = H2H1InboundBody.OpenDeclaredStream(8);
        var sink = new RecordingStream();
        var pumping = body.WriteRawAsync(sink, CancellationToken.None);
        Assert.IsTrue(body.TryAppend("abcdefgh"u8, endStream: false));
        Assert.IsTrue(body.TryAppend(ReadOnlySpan<byte>.Empty, endStream: true));
        Assert.AreEqual(8, await pumping.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual("abcdefgh", Encoding.ASCII.GetString(sink.ToArray()));
        body.Return();
    }
    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("origin closed");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("origin closed"));
    }

    [TestMethod]
    public void DecodedRequest_RejectsProtocolErrors_AndGrowsTheLineBuffer()
    {
        var upper = new H2H1DecodedRequest();
        upper.AddHeader("X-A".GetByteString(), "b".GetByteString(), false);
        Assert.AreEqual("HTTP/2 header name is empty or not lowercase.", upper.RstReason);

        var empty = new H2H1DecodedRequest();
        empty.AddHeader("".GetByteString(), "b".GetByteString(), false);
        Assert.IsFalse(empty.IsFast(true));

        var order = new H2H1DecodedRequest();
        order.AddHeader("x-a".GetByteString(), "b".GetByteString(), false);
        order.AddHeader(":path".GetByteString(), "/".GetByteString(), false);
        Assert.IsTrue(order.RstReason!.Contains("pseudo-header", StringComparison.Ordinal));

        var forbidden = new H2H1DecodedRequest();
        forbidden.AddHeader(":method".GetByteString(), "GET".GetByteString(), false);
        forbidden.AddHeader("connection".GetByteString(), "close".GetByteString(), false);
        Assert.IsTrue(forbidden.RstReason!.Contains("forbidden", StringComparison.Ordinal));

        var te = new H2H1DecodedRequest();
        te.AddHeader(":method".GetByteString(), "GET".GetByteString(), false);
        te.AddHeader("te".GetByteString(), "gzip".GetByteString(), false);
        Assert.IsTrue(te.RstReason!.Contains("trailers", StringComparison.Ordinal));

        var length = new H2H1DecodedRequest();
        length.AddHeader(":method".GetByteString(), "POST".GetByteString(), false);
        length.AddHeader("content-length".GetByteString(), "nope".GetByteString(), false);
        Assert.IsTrue(length.RstReason!.Contains("content-length", StringComparison.Ordinal));
        length.AddHeader("content-length".GetByteString(), "1".GetByteString(), false);
        Assert.IsTrue(length.RstReason!.Contains("content-length", StringComparison.Ordinal));

        var host = new H2H1DecodedRequest();
        host.AddHeader(":method".GetByteString(), "POST".GetByteString(), false);
        host.AddHeader("host".GetByteString(), "example.test".GetByteString(), false);
        Assert.IsTrue(host.SawHost);
        Assert.IsTrue(host.IsFast(true));
        Assert.IsTrue(host.IsFast(false));

        var sized = new H2H1DecodedRequest();
        sized.AddHeader(":method".GetByteString(), "POST".GetByteString(), false);
        sized.AddHeader("content-length".GetByteString(), "100".GetByteString(), false);
        Assert.IsTrue(sized.IsFast(false));
        var large = new H2H1DecodedRequest();
        large.AddHeader(":method".GetByteString(), "POST".GetByteString(), false);
        large.AddHeader("content-length".GetByteString(), "4194304".GetByteString(), false);
        Assert.IsTrue(large.IsFast(false));
        var oversized = new H2H1DecodedRequest();
        oversized.AddHeader(":method".GetByteString(), "POST".GetByteString(), false);
        oversized.AddHeader("content-length".GetByteString(), "3000000000".GetByteString(), false);
        Assert.IsFalse(oversized.IsFast(false));

        var patch = new H2H1DecodedRequest();
        patch.AddHeader(":method".GetByteString(), "PATCH".GetByteString(), false);
        Assert.IsFalse(patch.IsFast(true));

        var tunnel = new H2H1DecodedRequest();
        tunnel.AddHeader(":method".GetByteString(), "CONNECT".GetByteString(), false);
        tunnel.AddHeader(":protocol".GetByteString(), "websocket".GetByteString(), false);
        Assert.AreEqual("websocket", tunnel.Protocol);
        Assert.IsFalse(tunnel.IsFast(true));

        var unknown = new H2H1DecodedRequest();
        unknown.AddHeader(":foo".GetByteString(), "bar".GetByteString(), false);
        Assert.IsTrue(unknown.RstReason!.Contains("not recognized", StringComparison.Ordinal));

        var grown = new H2H1DecodedRequest();
        grown.AddHeader(":method".GetByteString(), "PUT".GetByteString(), false);
        var wide = new string('a', 200);
        grown.AddHeader("x-one".GetByteString(), wide.GetByteString(), false);
        grown.AddHeader("x-two".GetByteString(), wide.GetByteString(), false);
        Assert.IsTrue(grown.LineLength > 256);
        Assert.IsTrue(grown.IsFast(false));
        grown.CopyHeaders(new HeaderCollection());

        var body = new H2H1InboundBody(4);
        Assert.IsTrue(body.TryAppend("ab"u8, false));
        Assert.IsFalse(body.TryAppend("toolong"u8, true));
        Assert.IsTrue(body.TryAppend("cd"u8, true));
        var exact = new H2H1InboundBody(2);
        Assert.IsFalse(exact.TryAppend("a"u8, true));
        exact.Cancel();
        exact.Return();
        body.Return();
    }

    [TestMethod]
    public void InlineParse_WritesIntoTheCallerBuffer_AndResetReusesTheRequest()
    {
        var message = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray();
        var dest = new byte[128];
        var head = H2H1HpackResponseReader.TryParseInline(message, default, dest, 9, dest.Length - 18);
        Assert.AreEqual(H2H1HpackResponseReader.InlineKind.Ok, head.Kind);
        Assert.AreEqual(200, head.StatusCode);
        Assert.AreEqual(2, head.ContentLength);
        Assert.IsTrue(head.HpackLength > 0);
        Assert.IsTrue(head.Consumed < message.Length);

        var tiny = H2H1HpackResponseReader.TryParseInline(message, default, dest, 0, 1);
        Assert.AreEqual(H2H1HpackResponseReader.InlineKind.Overflow, tiny.Kind);

        var partial = H2H1HpackResponseReader.TryParseInline(message.AsSpan(0, 8), default, dest, 0, dest.Length);
        Assert.AreEqual(H2H1HpackResponseReader.InlineKind.NeedMore, partial.Kind);

        var decoded = new H2H1DecodedRequest();
        decoded.AddHeader(":method".GetByteString(), "GET".GetByteString(), false);
        decoded.AddHeader(":path".GetByteString(), "/a".GetByteString(), false);
        decoded.AddHeader(":authority".GetByteString(), "h".GetByteString(), false);
        Assert.AreEqual("GET", decoded.Method);
        Assert.AreEqual("/a", decoded.Path);
        Assert.AreEqual("h", decoded.Authority);
        decoded.Reset();
        Assert.IsFalse(decoded.HasMethod);
        Assert.AreEqual(0, decoded.PathLength);
        decoded.AddHeader(":method".GetByteString(), "HEAD".GetByteString(), false);
        Assert.AreEqual("HEAD", decoded.Method);
        Assert.AreEqual(string.Empty, decoded.Path);
    }

    [TestMethod]
    public void Eligibility_RejectsInterceptionPoliciesAndMiddleware()
    {
        var endPoint = ForwardEndPoint(9);
        var continueServer = new ProxyServer { Enable100ContinueBehaviour = true };
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(continueServer, endPoint));
        var auth = new ProxyServer { EnableWinAuth = true };
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(auth, endPoint));
        var custom = new ProxyServer { GetCustomUpStreamProxyFunc = _ => Task.FromResult<IExternalProxy?>(null) };
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(custom, endPoint));
        var compressed = new ProxyServer { ResponseCompression = new ResponseCompressionConfig { Enabled = true } };
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(compressed, endPoint));
        var inflate = new ProxyServer { RequestDecompression = new RequestDecompressionConfig { Enabled = true } };
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(inflate, endPoint));
        var contributor = new ProxyServer { ResponseHeaderContributor = _ => { } };
        Assert.IsFalse(H2H1SessionlessFastPath.ConnectionEligible(contributor, endPoint));

        Assert.IsFalse(Eligible(new ReverseProxyOptions
        {
            GlobalMiddleware = new IProxyMiddleware[] { new NopMiddleware() },
        }));
        Assert.IsFalse(Eligible(new ReverseProxyOptions
        {
            Middleware = new IProxyMiddleware[] { new NopMiddleware() },
        }));
        Assert.IsFalse(Eligible(new ReverseProxyOptions
        {
            Middleware = new IProxyMiddleware[] { new SessionMiddleware() },
        }));
        Assert.IsFalse(Eligible(PolicyOptions("extAuth")));
        Assert.IsFalse(Eligible(PolicyOptions("connectionLimit")));
    }

    [TestMethod]
    public async Task TryStart_RejectsBadBlocks_AndFallsBackWithoutASessionOnTheHotPath()
    {
        using var meter = EnableMetrics();
        Assert.IsTrue(ProxyMetrics.RequestMetricsEnabled);
        await using var origin = new ScriptedOrigin();
        origin.Enqueue("HTTP/1.1 101 Switching Protocols\r\nConnection: close\r\n\r\n");
        origin.Enqueue("HTTP/1.1 204 No Content\r\nContent-Length: 5\r\nConnection: close\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\nab");
        origin.Start();

        await using var harness = FastHarness.Start(origin.Port);
        Assert.IsNull(harness.Try(GetBlock(), 1, true, isClient: false));

        var tiny = new Decoder(1, 4096);
        var tooLarge = harness.Try(GetBlock(), 1, true, tiny);
        Assert.IsNotNull(tooLarge);
        await tooLarge!;

        await Assert.ThrowsExactlyAsync<IOException>(() => harness.Try(new byte[] { 0x80 }, 1, true)!);

        var noMethod = harness.Try(Encode((":path", "/")), 1, true);
        Assert.IsNotNull(noMethod);
        await noMethod!;

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => harness.Try(GetBlock(), 2, true)!);

        harness.State.ServerGoingAway = true;
        harness.State.ServerLastStreamId = 0;
        var refused = harness.Try(GetBlock(), 1, true);
        Assert.IsNotNull(refused);
        await refused!;
        harness.State.ServerGoingAway = false;

        var forbidden = harness.Try(Encode((":method", "GET"), (":path", "/"), (":scheme", "https"), ("connection", "close")), 3, true);
        Assert.IsNotNull(forbidden);
        await forbidden!;

        var posted = harness.Try(Encode((":method", "POST"), (":path", "/"), (":scheme", "https"), ("content-length", "4")), 5, true);
        Assert.IsNotNull(posted);
        await posted!;

        harness.State.Http2RelayValidation = PolicyMode.Observe;
        var observed = harness.Try(Encode((":method", "PATCH"), (":path", "/z"), (":scheme", "https"), ("x-a", "b")), 7, true);
        Assert.IsNotNull(observed);
        await observed!;
        harness.State.Http2RelayValidation = PolicyMode.Enforce;

        var tunnel = harness.Try(Encode((":method", "CONNECT"), (":protocol", "websocket"), (":scheme", "https"), (":path", "/")), 9, true);
        Assert.IsNotNull(tunnel);
        await tunnel!;

        await DrainFast(harness, 11);
        await DrainFast(harness, 13);
        await DrainFast(harness, 15);
        await DrainFast(harness, 17);

        var first = harness.State.RegisterSessionless(31);
        var again = harness.State.RegisterSessionless(31);
        Assert.AreSame(first, again);
    }

    [TestMethod]
    public async Task BodilessRunner_ReusesAWarmKeepAliveOrigin()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        var before = H2H1SessionlessFastPath.BodilessRunnerCompletions;
        await DrainFast(harness, 1);
        await DrainFast(harness, 3);
        Assert.IsTrue(H2H1SessionlessFastPath.BodilessRunnerCompletions > before);
        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    [TestMethod]
    public async Task StreamingContentLengthResponse_ReturnsTheOriginToThePool()
    {
        var body = new string('B', 9000);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 9000\r\n\r\n" + body);
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 9000\r\n\r\n" + body);
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        await DrainFast(harness, 3);
        Assert.AreEqual(1, origin.Accepted, "a finished keep-alive body must reuse the origin connection");
        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    /// <summary>
    ///     A known-length response whose body bytes are already buffered leaves its <c>HEADERS</c> and its first
    ///     <c>DATA</c> frame in one transport write. A separate head write costs an extra TLS record and, on a lossy
    ///     path, an extra datagram the client must take before it has anything.
    /// </summary>
    [TestMethod]
    public async Task BufferedKnownLengthResponse_CoalescesHeadAndFirstDataIntoOneWrite()
    {
        const int bodyBytes = 64 * 1024;
        var body = new string('C', bodyBytes);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        harness.State.ClientSendFlow.OnInitialWindowSizeChanged(8 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(0, 8 * 1024 * 1024);
        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var wire = capture.ToArray();
        var lengths = capture.Lengths.ToArray();
        Assert.IsTrue(lengths.Length >= 1, "at least the head reached the transport");
        Assert.AreEqual((byte)Http2FrameType.Headers, wire[3],
            "the first frame on the wire is HEADERS");

        // The discriminator is the write boundary, not the concatenated byte stream: a head written on its own is a write
        // that ends at the last byte of the HEADERS frame. The coalesced write continues past it into the leading DATA.
        var headLength = (wire[0] << 16) | (wire[1] << 8) | wire[2];
        var headEnd = 9 + headLength;
        var firstWrite = lengths[0];
        Assert.IsTrue(firstWrite > headEnd,
            "the head left on its own: a " + firstWrite + "-byte write ends at the " + headEnd + "-byte head");
        Assert.AreEqual((byte)Http2FrameType.Data, wire[headEnd + 3],
            "the frame right after HEADERS is DATA in the same write");
    }

    /// <summary>
    ///     A bodiless response keeps its head as a single immediate write carrying <c>END_STREAM</c>. There is no body for
    ///     the head to join, so the coalescing decision must leave it alone.
    /// </summary>
    [TestMethod]
    public async Task BodilessResponses_FlushAHeadWithEndStreamAndNoData()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 204 No Content\r\n\r\n");
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        await DrainFast(harness, 1);
        await DrainFast(harness, 3);
        await harness.FlushFrames();

        var lengths = capture.Lengths.ToArray();
        Assert.AreEqual(2, lengths.Length,
            "a bodiless response is one write, got [" + string.Join(',', lengths) + "]");

        var wire = capture.ToArray();
        var offset = 0;
        for (var i = 0; i < lengths.Length; i++)
        {
            Assert.AreEqual((byte)Http2FrameType.Headers, wire[offset + 3], "write " + i + " is a HEADERS frame");
            Assert.AreEqual((byte)Http2FrameFlag.EndStream, (byte)(wire[offset + 4] & (byte)Http2FrameFlag.EndStream),
                "write " + i + " carries END_STREAM");
            var frameLength = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            offset += 9 + frameLength;
        }

        Assert.AreEqual(wire.Length, offset, "the bodiless responses wrote nothing past their heads");
    }

    /// <summary>
    ///     A chunked origin response has no body the head could join, so the head keeps its own write and the chunk
    ///     boundaries that follow stay immediate.
    /// </summary>
    [TestMethod]
    public async Task ChunkedOriginResponse_KeepsTheHeadOnItsOwnWrite()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\nping\r\n0\r\n\r\n");
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var lengths = capture.Lengths.ToArray();
        Assert.IsTrue(lengths.Length >= 1, "the head reached the transport");
        var wire = capture.ToArray();
        Assert.AreEqual((byte)Http2FrameType.Headers, wire[3], "the chunked head is a HEADERS frame");
        Assert.IsTrue(wire.Length > 9, "the chunked body followed the head");
    }

    /// <summary>
    ///     A known-length response whose body has not reached the origin buffer when the head is parsed keeps the head on
    ///     its own immediate write. This is the early-headers shape: the head must never wait on a socket read.
    /// </summary>
    [TestMethod]
    public async Task KnownLengthResponseWithBodyNotYetBuffered_FlushesTheHeadAlone()
    {
        const int bodyBytes = 64 * 1024;
        var body = new string('D', bodyBytes);
        await using var origin = new ScriptedOrigin
        {
            KeepOpen = true,
            SplitHeadFromBody = TimeSpan.FromMilliseconds(60),
        };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        harness.State.ClientSendFlow.OnInitialWindowSizeChanged(8 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(0, 8 * 1024 * 1024);
        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var wire = capture.ToArray();
        var lengths = capture.Lengths.ToArray();
        Assert.IsTrue(lengths.Length >= 2, "the head and the body left as separate writes: [" + string.Join(',', lengths) + "]");
        Assert.AreEqual((byte)Http2FrameType.Headers, wire[3], "the first frame is the HEADERS frame");

        // The first write ends exactly at the head: no DATA could join it because the body was still in flight.
        var headLength = (wire[0] << 16) | (wire[1] << 8) | wire[2];
        Assert.AreEqual(9 + headLength, lengths[0],
            "the head left on its own, so the first write is exactly the head: a " + lengths[0] + "-byte write");
    }

    /// <summary>
    ///     A small known-length response whose head and body are already buffered is framed as one complete
    ///     HEADERS + DATA batch. An idle writer must write that complete batch inline instead of queueing it on the
    ///     drain channel, so the response does not wait on a background task wakeup.
    /// </summary>
    [TestMethod]
    public async Task CoalescedSmallResponse_WritesCompleteBatchInline()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello");
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        var inlineBefore = harness.Writer.InlineBatchWrites;
        var queuedBefore = harness.Writer.QueuedBatchWrites;
        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var lengths = capture.Lengths.ToArray();
        Assert.AreEqual(1, lengths.Length,
            "the complete response leaves as one write: [" + string.Join(',', lengths) + "]");
        Assert.AreEqual(0, harness.Writer.HighWaterMark,
            "a complete response batch on an idle writer must write inline, not queue on the channel");
        Assert.AreEqual(0, harness.Writer.PendingFrameCount, "the inline batch never enters the queue");
        Assert.AreEqual(inlineBefore + 1, harness.Writer.InlineBatchWrites,
            "the ready response write ran inline on the completing thread");
        Assert.AreEqual(queuedBefore, harness.Writer.QueuedBatchWrites,
            "the ready response write must not queue a background drain item");
    }

    /// <summary>
    ///     A small known-length response whose body arrives after the head is framed later as one complete
    ///     HEADERS + DATA batch; an idle writer must write it inline instead of queueing it on the drain channel.
    /// </summary>
    [TestMethod]
    public async Task HeadersAndBodyResponse_WritesCompleteBatchInline()
    {
        const int bodyBytes = 512;
        var body = new string('E', bodyBytes);
        await using var origin = new ScriptedOrigin
        {
            KeepOpen = true,
            SplitHeadFromBody = TimeSpan.FromMilliseconds(60),
        };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        var inlineBefore = harness.Writer.InlineBatchWrites;
        var queuedBefore = harness.Writer.QueuedBatchWrites;
        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var lengths = capture.Lengths.ToArray();
        Assert.AreEqual(1, lengths.Length,
            "the framed HEADERS + DATA batch is one write: [" + string.Join(',', lengths) + "]");
        Assert.AreEqual(0, harness.Writer.HighWaterMark,
            "a complete HEADERS + DATA response batch must write inline, not queue on the channel");
        Assert.AreEqual(0, harness.Writer.PendingFrameCount, "the inline batch never enters the queue");
        Assert.AreEqual(inlineBefore + 1, harness.Writer.InlineBatchWrites,
            "the ready response write ran inline on the completing thread");
        Assert.AreEqual(queuedBefore, harness.Writer.QueuedBatchWrites,
            "the ready response write must not queue a background drain item");
    }

    /// <summary>
    ///     A HEAD response with a declared body is sent as a complete END_STREAM HEADERS block. An idle writer must
    ///     write that complete batch inline instead of queueing it on the drain channel.
    /// </summary>
    [TestMethod]
    public async Task HeadersOnlyEndStreamResponse_WritesCompleteBatchInline()
    {
        const int bodyBytes = 10;
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n0123456789");
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        var inlineBefore = harness.Writer.InlineBatchWrites;
        var queuedBefore = harness.Writer.QueuedBatchWrites;
        var task = harness.Try(Encode(
            (":method", "HEAD"), (":scheme", "https"), (":path", "/"), (":authority", "localhost")), 1, true);
        Assert.IsNotNull(task);
        await task!;
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await harness.FlushFrames();

        var lengths = capture.Lengths.ToArray();
        Assert.AreEqual(1, lengths.Length,
            "the END_STREAM HEADERS-only response leaves as one write: [" + string.Join(',', lengths) + "]");
        Assert.AreEqual(0, harness.Writer.HighWaterMark,
            "a complete END_STREAM HEADERS response batch must write inline, not queue on the channel");
        Assert.AreEqual(0, harness.Writer.PendingFrameCount, "the inline batch never enters the queue");
        Assert.AreEqual(inlineBefore + 1, harness.Writer.InlineBatchWrites,
            "the ready response write ran inline on the completing thread");
        Assert.AreEqual(queuedBefore, harness.Writer.QueuedBatchWrites,
            "the ready response write must not queue a background drain item");
    }

    /// <summary>
    ///     A complete response batch whose downstream write would block is still handed to the fallback path:
    ///     the parked inline write releases the socket and the queued batch drains after it, in order.
    /// </summary>
    [TestMethod]
    public async Task BlockedCompleteBatchWrite_CompletesAndDrainsQueuedBatchInOrder()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var output = new GatedWriteStream(gate.Task);
        var writer = new Http2FrameWriter(output);
        var inlineBefore = writer.InlineBatchWrites;
        var queuedBefore = writer.QueuedBatchWrites;
        var first = new byte[16];
        writer.EnqueueRentedSlice(first, 0, first.Length, flushImmediately: true, completeBatch: true);
        Assert.AreEqual(inlineBefore + 1, writer.InlineBatchWrites,
            "the ready batch claims the idle socket inline");
        await output.FirstWriteParked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = new byte[24];
        writer.EnqueueRentedSlice(second, 0, second.Length, flushImmediately: true, completeBatch: true);
        Assert.AreEqual(queuedBefore + 1, writer.QueuedBatchWrites,
            "a blocked writer falls back to the queued drain");

        gate.SetResult();
        await writer.DisposeAsync();
        Assert.AreEqual(2, output.WriteCount);
        Assert.AreEqual(40, output.TotalBytes);
    }

    [TestMethod]
    public async Task StreamingContentLengthResponse_BatchesFullDataFrames()
    {
        const int bodyBytes = 256 * 1024;
        var body = new string('B', bodyBytes);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        harness.State.ClientSendFlow.OnInitialWindowSizeChanged(8 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(0, 8 * 1024 * 1024);
        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var lengths = capture.Lengths.ToArray();
        // The bulk pump hands the writer one TLS record group per slot — four aligned frames — so the body
        // leaves in ~64 KiB writes, one TLS 1.3 transport write per slot. Every write is a whole slot or the tail.
        var slotWire = 4 * (9 + Http2Helper.TlsAlignedDataFrame(16384));
        var fullSlots = 0;
        foreach (var n in lengths)
        {
            if (n == slotWire)
                fullSlots++;
        }

        Assert.IsTrue(fullSlots >= 3,
            "a 256 KiB body leaves full four-frame slots, got [" + string.Join(',', lengths) + "]");
        Assert.IsTrue(lengths[0] < slotWire || lengths[0] < 2 * slotWire,
            "the first write carries the head: " + lengths[0]);

        var payloads = new List<int>();
        var wire = capture.ToArray();
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var len = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + len > wire.Length)
                break;
            if (wire[offset + 3] == (byte)Http2FrameType.Data)
                payloads.Add(len);
            offset += 9 + len;
        }

        var payloadTotal = 0;
        foreach (var n in payloads)
            payloadTotal += n;
        Assert.AreEqual(bodyBytes, payloadTotal, "every body byte must reach the client exactly once");
        int frame = Http2Helper.TlsAlignedDataFrame(16384);

        // The head and the frame the origin had already buffered share the first write, so that frame carries only the
        // buffered bytes. Every frame after it is a full TLS-aligned frame up to the body's own tail.
        Assert.IsTrue(payloads[0] <= frame, "the coalesced first frame is a whole frame at most: " + payloads[0]);
        for (var i = 1; i < payloads.Count - 1; i++)
            Assert.AreEqual(frame, payloads[i], "frame " + i + " of " + payloads.Count + " is full");
        Assert.IsTrue(payloads[^1] <= frame, "the tail is at most one frame: " + payloads[^1]);
        var lastStart = offset - (9 + payloads[^1]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, (byte)(wire[lastStart + 4] & (byte)Http2FrameFlag.EndStream));

        // Every body byte must also arrive in order: the ping-pong pair hands buffers over, so a mis-ordered
        // slot would show up as a run of wrong characters rather than a length mismatch.
        var bodyStart = 0;
        while (bodyStart + 9 <= wire.Length && wire[bodyStart + 3] != (byte)Http2FrameType.Data)
        {
            var len = (wire[bodyStart] << 16) | (wire[bodyStart + 1] << 8) | wire[bodyStart + 2];
            bodyStart += 9 + len;
        }

        var payloadText = new StringBuilder();
        offset = bodyStart;
        while (offset + 9 <= wire.Length)
        {
            var len = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + len > wire.Length)
                break;
            if (wire[offset + 3] == (byte)Http2FrameType.Data)
                payloadText.Append(Encoding.ASCII.GetString(wire, offset + 9, len));
            offset += 9 + len;
        }

        Assert.AreEqual(body, payloadText.ToString(), "the bulk body must arrive byte-for-byte in order");
    }

    /// <summary>
    ///     A body larger than the default 65,535-byte HTTP/2 send window parks the bulk pump after the first
    ///     batch. When the peer replenishes the window, the second slot's first batch is flow-control-limited
    ///     to the 4,096-byte floor and rents a small buffer; the next time that slot is reused it must hold a
    ///     full four-frame batch (65,448 wire bytes). The slot must be sized for the full batch on first rent,
    ///     so the reuse must not throw ArgumentOutOfRangeException and reset the stream.
    /// </summary>
    [TestMethod]
    public async Task StreamingContentLengthResponse_WindowReplenishedAfterSmallFirstSlot_CompletesWithoutReset()
    {
        const int bodyBytes = 256 * 1024;
        var body = new string('W', bodyBytes);
        await using var origin = new ScriptedOrigin
        {
            KeepOpen = true,
            // Deliver the head before the body so the head flushes alone and the first bulk batch is a full
            // four-frame slot that drains the default 65,535-byte window.
            SplitHeadFromBody = TimeSpan.FromMilliseconds(60),
        };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);

        // Leave the default 65,535-byte connection and stream windows in place: the first batch drains the
        // window and the pump parks on the second slot before the test replenishes it.
        var rentsBefore = H2H1SessionlessFastPath.BulkSlotRents;
        var returnsBefore = H2H1SessionlessFastPath.BulkSlotReturns;
        var waitersBefore = harness.State.ClientSendFlow.WaiterAllocations;

        var started = harness.Try(GetBlock(), 1, true);
        Assert.IsNotNull(started);

        // Wait until the pump has actually suspended in ReserveAsync for the next slot. The first batch
        // drained the default 65,535-byte window, so the parked reservation asks for the 4,096-byte floor.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (harness.State.ClientSendFlow.WaiterAllocations == waitersBefore && DateTime.UtcNow < deadline)
            await Task.Delay(5);

        Assert.IsTrue(harness.State.ClientSendFlow.WaiterAllocations > waitersBefore,
            "the pump must park on the default 65,535-byte window before the test replenishes it");

        // Replenish both windows. The parked slot wakes with the 4,096-byte floor and rents a small buffer;
        // the following full batch must still fit when that slot is reused.
        harness.State.ClientSendFlow.OnWindowUpdate(0, 8 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(1, 8 * 1024 * 1024);

        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await harness.FlushFrames();

        var wire = capture.ToArray();
        var offset = 0;
        var payloadTotal = 0;
        var sawReset = false;
        var payloadText = new StringBuilder();
        while (offset + 9 <= wire.Length)
        {
            var len = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + len > wire.Length)
                break;
            var type = (Http2FrameType)wire[offset + 3];
            if (type == Http2FrameType.RstStream)
                sawReset = true;
            else if (type == Http2FrameType.Data)
            {
                payloadTotal += len;
                payloadText.Append(Encoding.ASCII.GetString(wire, offset + 9, len));
            }

            offset += 9 + len;
        }

        Assert.IsFalse(sawReset, "the under-sized slot must not reset the stream with INTERNAL_ERROR");
        Assert.AreEqual(bodyBytes, payloadTotal, "every body byte must reach the client exactly once");
        Assert.AreEqual(body, payloadText.ToString(), "the bulk body must arrive byte-for-byte in order");

        var rents = H2H1SessionlessFastPath.BulkSlotRents - rentsBefore;
        var returns = H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore;
        Assert.AreEqual(2, rents, "the bulk response rents exactly the two ping-pong slots");
        Assert.AreEqual(rents, returns, "every rented slot must return to the pool");
    }

    /// <summary>
    ///     A known-length response whose head and first body bytes arrive together coalesces the HEADERS
    ///     frames into the first bulk slot (prefix > 0). The slot must be sized for the head prefix plus
    ///     a full four-frame batch, so the coalesced response completes without resetting the stream.
    /// </summary>
    [TestMethod]
    public async Task BufferedKnownLengthResponse_CoalescedHeadWithLargeBody_CompletesWithoutReset()
    {
        const int bodyBytes = 256 * 1024;
        var body = new string('E', bodyBytes);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        harness.State.ClientSendFlow.OnInitialWindowSizeChanged(8 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(0, 8 * 1024 * 1024);

        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var wire = capture.ToArray();
        var lengths = capture.Lengths.ToArray();
        Assert.IsTrue(lengths.Length >= 1, "at least the head reached the transport");
        var headLength = (wire[0] << 16) | (wire[1] << 8) | wire[2];
        var headEnd = 9 + headLength;
        Assert.IsTrue(lengths[0] > headEnd,
            "the head must be coalesced with the first DATA frame (prefix > 0): a " + lengths[0] + "-byte write");

        var offset = 0;
        var payloadTotal = 0;
        var sawReset = false;
        var payloadText = new StringBuilder();
        while (offset + 9 <= wire.Length)
        {
            var len = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + len > wire.Length)
                break;
            var type = (Http2FrameType)wire[offset + 3];
            if (type == Http2FrameType.RstStream)
                sawReset = true;
            else if (type == Http2FrameType.Data)
            {
                payloadTotal += len;
                payloadText.Append(Encoding.ASCII.GetString(wire, offset + 9, len));
            }

            offset += 9 + len;
        }

        Assert.IsFalse(sawReset, "the coalesced head slot must not reset the stream");
        Assert.AreEqual(bodyBytes, payloadTotal, "every body byte must reach the client exactly once");
        Assert.AreEqual(body, payloadText.ToString(), "the bulk body must arrive byte-for-byte in order");
    }
    /// <summary>
    ///     The ping-pong pair reuses its two slots for the whole response and returns both, so a bulk body
    ///     must not leak a pooled slab per batch.
    /// </summary>
    [TestMethod]
    public async Task StreamingContentLengthResponse_PingPongSlotsBalanceRentsAndReturns()
    {
        const int bodyBytes = 512 * 1024;
        var body = new string('Q', bodyBytes);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        harness.State.ClientSendFlow.OnInitialWindowSizeChanged(16 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(0, 16 * 1024 * 1024);

        var rentsBefore = H2H1SessionlessFastPath.BulkSlotRents;
        var returnsBefore = H2H1SessionlessFastPath.BulkSlotReturns;

        await DrainFast(harness, 1);
        await harness.FlushFrames();

        var rents = H2H1SessionlessFastPath.BulkSlotRents - rentsBefore;
        var returns = H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore;
        Assert.AreEqual(2, rents, "one bulk response rents exactly the two ping-pong slots");
        Assert.AreEqual(rents, returns, "every rented slot must return to the pool");

        // Two slots for a 16-frame body prove the buffers are reused rather than rented per batch.
        var dataFrames = CountFrames(capture.ToArray(), Http2FrameType.Data);
        Assert.IsTrue(dataFrames >= 8, "the body left as at least eight DATA frames, got " + dataFrames);
    }

    /// <summary>
    ///     A stream reset in the middle of a bulk body stops the pump, and both slots still return cleanly:
    ///     an aborted response must not strand a pooled slab or keep reading the origin.
    /// </summary>
    [TestMethod]
    [Timeout(15000)]
    public async Task BulkResponse_WriterQueueOverflow_TearsDownConnectionAndReturnsSlots()
    {
        const int bodyBytes = 256 * 1024;
        var body = new string('F', bodyBytes);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var stall = new FrameWriteStallStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: stall);
        harness.State.ClientSendFlow.OnInitialWindowSizeChanged(8 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(0, 8 * 1024 * 1024);
        var rentsBefore = H2H1SessionlessFastPath.BulkSlotRents;
        var returnsBefore = H2H1SessionlessFastPath.BulkSlotReturns;

        var primer = ArrayPool<byte>.Shared.Rent(32);
        harness.Writer.EnqueueRented(primer, 32);
        await stall.WriteStarted.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < Http2FrameWriter.MaxQueuedFrames; i++)
        {
            var rented = ArrayPool<byte>.Shared.Rent(32);
            harness.Writer.EnqueueRented(rented, 32);
        }

        Assert.IsNotNull(harness.Try(GetBlock(), 1, true));
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsInstanceOfType<IOException>(harness.Writer.WriterFault);
        Assert.IsNotNull(harness.State.WriterFault);
        Assert.IsTrue(harness.State.CancellationTokenSource.IsCancellationRequested,
            "a faulted bulk writer must abort the owning connection");

        var rents = H2H1SessionlessFastPath.BulkSlotRents - rentsBefore;
        var returns = H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore;
        Assert.AreEqual(rents, returns, "fault teardown must return every bulk slot it rented");
    }

    [TestMethod]
    public async Task StreamingContentLengthResponse_CancelMidBodyReturnsBothSlots()
    {
        const int bodyBytes = 512 * 1024;
        var body = new string('R', bodyBytes);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: " + bodyBytes + "\r\n\r\n" + body);
        origin.Start();
        var capture = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: capture);
        harness.State.ClientSendFlow.OnInitialWindowSizeChanged(16 * 1024 * 1024);
        harness.State.ClientSendFlow.OnWindowUpdate(0, 16 * 1024 * 1024);

        var rentsBefore = H2H1SessionlessFastPath.BulkSlotRents;
        var returnsBefore = H2H1SessionlessFastPath.BulkSlotReturns;

        var started = harness.Try(GetBlock(), 1, true);
        Assert.IsNotNull(started);
        await Task.Delay(20);
        harness.Cancel();
        try
        {
            await started!;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
            or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
        }

        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var rents = H2H1SessionlessFastPath.BulkSlotRents - rentsBefore;
        var returns = H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore;
        Assert.AreEqual(rents, returns,
            "a cancelled bulk response must still return every slot it rented: rented " + rents +
            ", returned " + returns);
    }

    private static int CountFrames(byte[] wire, Http2FrameType type)
    {
        var count = 0;
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var len = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + len > wire.Length)
                break;
            if (wire[offset + 3] == (byte)type)
                count++;
            offset += 9 + len;
        }

        return count;
    }

    private static int SumDataPayload(byte[] wire)
    {
        var total = 0;
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var len = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + len > wire.Length)
                break;
            if (wire[offset + 3] == (byte)Http2FrameType.Data)
                total += len;
            offset += 9 + len;
        }

        return total;
    }

    [TestMethod]
    public async Task BodilessRunner_ParksTheOriginReadThenCompletes()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        origin.PauseAfterRequest = pause.Task;
        var before = H2H1SessionlessFastPath.BodilessRunnerCompletions;
        var task = harness.Try(GetBlock(), 3, true);
        Assert.IsNotNull(task);
        await Task.Delay(80);
        pause.TrySetResult();
        await task!;
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(H2H1SessionlessFastPath.BodilessRunnerCompletions > before);
        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    [TestMethod]
    public async Task BodilessRunner_ParksTheOriginWriteUntilThePeerReads()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var origin = new ScriptedOrigin { KeepOpen = true, HoldBeforeNextRead = hold.Task };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        origin.ShrinkReceiveBuffer();
        var before = H2H1SessionlessFastPath.BodilessRunnerCompletions;
        var task = harness.Try(GetBlock(), 3, true);
        Assert.IsNotNull(task);
        await Task.Delay(80);
        hold.TrySetResult();
        await task!;
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(H2H1SessionlessFastPath.BodilessRunnerCompletions > before);
    }

    [TestMethod]
    public async Task BodilessRunner_CancelsAParkedOriginRead()
    {
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        origin.PauseAfterRequest = pause.Task;
        var task = harness.Try(GetBlock(), 3, true);
        Assert.IsNotNull(task);
        await Task.Delay(80);
        harness.Cancel();
        try
        {
            await task!;
            await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }

        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    [TestMethod]
    public async Task BodilessRunner_RetriesWhenThePooledOriginIsClosed()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        origin.CloseCurrent();
        await DrainFast(harness, 3);
        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    [TestMethod]
    public async Task BodilessRunner_HandsAWarmChunkedResponseToTheSlowPath()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n0\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        await DrainFast(harness, 3);
        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    [TestMethod]
    public async Task BodilessRunner_HandsChunkedResponsesToTheSlowPath()
    {
        await using var origin = new ScriptedOrigin();
        origin.Enqueue("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n0\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    [TestMethod]
    public async Task BodilessRunner_RetriesWhenTheOriginDropsTheResponse()
    {
        await using var origin = new ScriptedOrigin { DropNextResponse = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        await DrainFast(harness, 1);
        Assert.AreEqual(0, harness.State.BodilessActive);
    }

    [TestMethod]
    public async Task ResponseWaitsUntilTheConnectionPrefaceIsRelayed()
    {
        await using var origin = new ScriptedOrigin();
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nGET");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port, settingsRelayed: false);
        var task = harness.Try(GetBlock(), 1, true);
        Assert.IsNotNull(task);
        await Task.Delay(80);
        Assert.IsFalse(harness.State.PendingSynthetics.IsEmpty, "a response must not be written before the connection preface");
        harness.State.ServerSettingsRelayed.TrySetResult(true);
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task BodilessGet_SkipsTheStreamDictionaryAndBothFlowMaps()
    {
        await using var origin = new ScriptedOrigin();
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nGET");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port, settingsRelayed: false);
        var task = harness.Try(GetBlock(), 1, true);
        Assert.IsNotNull(task);
        await Task.Delay(80);
        Assert.AreEqual(0, harness.State.Streams.Count);
        Assert.AreEqual(1, harness.State.BodilessActive);
        Assert.AreEqual(0, harness.State.ClientSendFlow.TrackedStreamCount);
        Assert.AreEqual(0, harness.State.ServerSendFlow.TrackedStreamCount);
        Assert.IsFalse(harness.State.PendingSynthetics.IsEmpty);

        harness.State.ServerSettingsRelayed.TrySetResult(true);
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, harness.State.BodilessActive);
        Assert.AreEqual(0, harness.State.Streams.Count);
        Assert.AreEqual(0, harness.State.ClientSendFlow.TrackedStreamCount);
        Assert.AreEqual(0, harness.State.ServerSendFlow.TrackedStreamCount);
    }

    [TestMethod]
    public void CancelBodiless_ClearsTheShellWithoutAFlowEntry()
    {
        using var cts = new CancellationTokenSource();
        var connection = new Http2ConnectionState(1, cts);
        var shell = connection.StreamStatePool.RentSessionless(1);
        shell.SessionlessUntracked = true;
        Assert.IsTrue(connection.TrackBodiless(shell));
        var duplicate = connection.StreamStatePool.RentSessionless(1);
        Assert.IsFalse(connection.TrackBodiless(duplicate));
        Assert.AreEqual(1, connection.BodilessActive);

        Assert.IsTrue(H2H1SessionlessFastPath.CancelBodiless(connection, 1, out var removed));
        Assert.IsNotNull(removed);
        Assert.IsTrue(removed!.IsReset);
        Assert.IsTrue(removed.Cancellation.IsCancellationRequested);
        Assert.AreEqual(0, connection.BodilessActive);
        Assert.AreEqual(0, connection.Streams.Count);
        Assert.AreEqual(0, connection.ClientSendFlow.TrackedStreamCount);
        Assert.IsFalse(H2H1SessionlessFastPath.CancelBodiless(connection, 1, out _));

        var flow = new Http2FlowController();
        Assert.IsTrue(flow.TryReserveEphemeral(0));
        Assert.IsTrue(flow.TryReserveEphemeral(128));
        Assert.AreEqual(0, flow.TrackedStreamCount);
        Assert.IsFalse(flow.TryReserveEphemeral(Http2FlowController.InitialConnectionWindow + 1));
        Assert.AreEqual(0, flow.TrackedStreamCount);
        connection.ReturnStreamState(duplicate);
        connection.ReturnStreamState(removed);

        var reserved = connection.StreamStatePool.RentSessionless(3);
        Assert.IsTrue(H2H1SessionlessFastPath.TryReserveResponse(connection, reserved, 0));
        reserved.SessionlessUntracked = true;
        Assert.IsTrue(connection.ClientSendFlow.TryReserveEphemeral(Http2FlowController.InitialConnectionWindow));
        Assert.IsFalse(H2H1SessionlessFastPath.TryReserveResponse(connection, reserved, 10));
        Assert.IsTrue(reserved.SessionlessFlowRegistered);
        Assert.AreEqual(1, connection.ClientSendFlow.TrackedStreamCount);
        connection.ReturnStreamState(reserved);
    }

    [TestMethod]
    public async Task DuplicateBodilessGet_ResetsInsteadOfTrackingTwice()
    {
        await using var origin = new ScriptedOrigin();
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        var planted = harness.State.StreamStatePool.RentSessionless(1);
        planted.SessionlessUntracked = true;
        Assert.IsTrue(harness.State.TrackBodiless(planted));

        var task = harness.Try(GetBlock(), 1, true);
        Assert.IsNotNull(task);
        await task!.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(1, harness.State.BodilessActive);
        Assert.AreEqual(0, harness.State.Streams.Count);
        harness.State.ReleaseBodiless(1);
        harness.State.ReturnStreamState(planted);
    }

    [TestMethod]
    public void TlsStream_DoesNotRequireAnExplicitFlush()
    {
        using var tls = new TlsStream(Stream.Null);
        Assert.IsFalse(StreamExtensions.RequiresExplicitFlush(tls));
        Assert.IsTrue(StreamExtensions.RequiresExplicitFlush(new MemoryStream()));
    }

    private static bool Eligible(ReverseProxyOptions options)
    {
        var server = new ProxyServer { ReverseProxy = options };
        return H2H1SessionlessFastPath.ConnectionEligible(server, ForwardEndPoint(9));
    }

    private static ReverseProxyOptions PolicyOptions(string kind) => new()
    {
        Policies = new[] { new RoutePolicyConfig { Name = "p", Kind = kind, Limit = 1 } },
        Routes = new[]
        {
            new RouteConfig
            {
                Id = "r",
                ClusterId = "c",
                Match = new RouteMatch { Path = "/" },
                Policies = new[] { "p" },
            },
        },
    };

    private static TransparentProxyEndPoint ForwardEndPoint(int port) => new(IPAddress.Loopback, 0, true)
    {
        ForwardHost = "127.0.0.1",
        ForwardPort = port,
        ForwardCleartext = true,
    };

    private static byte[] GetBlock() => Encode((":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "localhost"));

    private static async Task DrainFast(FastHarness harness, int streamId)
    {
        var task = harness.Try(GetBlock(), streamId, true);
        Assert.IsNotNull(task);
        await task!;
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static byte[] Encode(params (string Name, string Value)[] headers)
    {
        var encoder = new Encoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var header in headers)
        {
            encoder.EncodeHeader(writer, Encoding.ASCII.GetBytes(header.Name), Encoding.ASCII.GetBytes(header.Value),
                false, HpackUtil.IndexType.None, true);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static MeterListener EnableMetrics()
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == ProxyMetrics.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => { });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { });
        listener.Start();
        return listener;
    }

    private static Task<H2H1HpackResponseReader.HeaderRead> ReadAsync(string message, int slice = int.MaxValue) =>
        ReadAsync(message, default, slice);

    private static async Task<H2H1HpackResponseReader.HeaderRead> ReadAsync(string message, HeaderWirePatch patch, int slice = int.MaxValue)
    {
        var bytes = Encoding.ASCII.GetBytes(message);
        await using var stream = new HttpStream(new ProxyServer(), new SliceStream(bytes, slice),
            new DefaultBufferPool(), CancellationToken.None);
        return await H2H1HpackResponseReader.ReadHeadersAsync(stream, patch, CancellationToken.None);
    }

    private static List<(string Name, string Value)> Decode(H2H1HpackResponseReader.HeaderRead read)
    {
        var decoder = new Decoder(64 * 1024, 4096);
        var listener = new Listener();
        decoder.Decode(read.Hpack.AsSpan(0, read.HpackLength), listener);
        Assert.IsFalse(decoder.EndHeaderBlock());
        return listener.Headers;
    }

    private static string Value(List<(string Name, string Value)> headers, string name)
    {
        foreach (var header in headers)
        {
            if (header.Name == name)
                return header.Value;
        }

        Assert.Fail("Missing header " + name);
        return string.Empty;
    }

    private static bool ContainsName(List<(string Name, string Value)> headers, string name)
    {
        foreach (var header in headers)
        {
            if (string.Equals(header.Name, name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private sealed class Listener : IHeaderListener
    {
        public List<(string Name, string Value)> Headers { get; } = new();

        public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
            Headers.Add((Encoding.ASCII.GetString(name.Span), Encoding.ASCII.GetString(value.Span)));

        public void AddHeader(HttpHeader header, bool sensitive) =>
            Headers.Add((header.Name, header.Value));
    }

    private sealed class SliceStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _slice;
        private int _pos;

        public SliceStream(byte[] data, int slice)
        {
            _data = data;
            _slice = slice;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _data.Length)
                return 0;
            var n = Math.Min(count, Math.Min(_slice, _data.Length - _pos));
            Buffer.BlockCopy(_data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task KnownLengthPost_SendsTheBodyWithTheHeaders()
    {
        await using var origin = new ScriptedOrigin { ReadContentLengthBody = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        var before = H2H1SessionlessFastPath.FastRequests;
        var started = harness.Try(Encode(
            (":method", "POST"), (":scheme", "https"), (":path", "/up"), (":authority", "localhost"),
            ("content-length", "4")), 1, false);
        Assert.IsNotNull(started);
        var body = await WaitForInboundBody(harness, 1);
        Assert.IsFalse(body.IsStreaming, "a small Content-Length POST must buffer instead of streaming");
        Assert.IsTrue(body.TryAppend("ping"u8, true));
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(H2H1SessionlessFastPath.FastRequests > before);
        Assert.IsTrue(origin.Transcript.Contains("POST /up HTTP/1.1", StringComparison.Ordinal), origin.Transcript);
        Assert.IsTrue(origin.Transcript.Contains("ping", StringComparison.Ordinal), origin.Transcript);
        Assert.AreEqual(1, origin.Accepted);
    }

    [TestMethod]
    public async Task KnownLengthPost_StreamsBodyIncrementallyBeforeEndStream()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true, ReadContentLengthBody = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        const int total = 2 * 1024 * 1024;
        var started = harness.Try(Encode(
            (":method", "POST"), (":scheme", "https"), (":path", "/stream"), (":authority", "localhost"),
            ("content-length", total.ToString())), 1, false);
        Assert.IsNotNull(started);
        var body = await WaitForInboundBody(harness, 1);
        Assert.IsTrue(body.IsStreaming, "a large Content-Length POST must stream instead of buffering the whole body");

        var first = new byte[64 * 1024];
        Array.Fill(first, (byte)'a');
        Assert.IsTrue(body.TryAppend(first, false));
        await origin.FirstBodyBytes.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(origin.FullBodyReceived.Task.IsCompleted,
            "the origin must observe the first batch before the rest of the body is sent");

        var rest = new byte[total - first.Length];
        Array.Fill(rest, (byte)'b');
        Assert.IsTrue(body.TryAppend(rest, true));
        await origin.FullBodyReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(total, origin.BodyBytes);
        Assert.AreEqual(1, origin.Accepted);
    }

    [TestMethod]
    public async Task ChunkedPost_PumpsTheBodyWhileTheOriginResponds()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        var before = H2H1SessionlessFastPath.FastRequests;
        var started = harness.Try(Encode(
            (":method", "POST"), (":scheme", "https"), (":path", "/chunk"), (":authority", "localhost")), 3, false);
        Assert.IsNotNull(started);
        var body = await WaitForInboundBody(harness, 3);
        Assert.IsTrue(body.IsStreaming, "a POST without content-length must stream as chunked");
        Assert.IsTrue(body.TryAppend("ping"u8, false));
        Assert.IsTrue(body.TryAppend(ReadOnlySpan<byte>.Empty, true));
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(H2H1SessionlessFastPath.FastRequests > before);
        Assert.IsTrue(origin.Transcript.Contains("Transfer-Encoding: chunked", StringComparison.Ordinal), origin.Transcript);
        Assert.IsTrue(origin.Transcript.Contains("ping", StringComparison.Ordinal), origin.Transcript);
        Assert.IsTrue(origin.Transcript.Contains("0\r\n\r\n", StringComparison.Ordinal), origin.Transcript);
    }

    [TestMethod]
    public async Task FlatRoute_AppliesForwardedHeadersAndRecordsTheAccessLog()
    {
        await using var origin = new ScriptedOrigin();
        origin.Enqueue("HTTP/1.1 204 No Content\r\n\r\n");
        origin.Start();
        var manager = new ClusterManager();
        await manager.ApplyAsync(
        [
            new ClusterConfig
            {
                Id = "c",
                Algorithm = LoadBalanceAlgorithm.RoundRobin,
                Destinations = [new DestinationConfig { Id = "a", Address = "127.0.0.1", Port = origin.Port }],
            },
        ]);
        var sink = new RecordingSink();
        await using var harness = FastHarness.Start(origin.Port, configure: proxy =>
        {
            proxy.ForwardedHeaders = new ForwardedHeadersConfig { XForwardedFor = ForwardedHeaderAction.Append };
            proxy.LiteAccessLogSink = sink;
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
                        ],
                    },
                ],
                ClusterManager = manager,
                RouteMatcher = new RouteMatcher(),
                LoadBalancer = new LoadBalancer(),
            };
        });
        await DrainFast(harness, 1);
        Assert.IsTrue(origin.Transcript.Contains("X-Mark: flat", StringComparison.Ordinal), origin.Transcript);
        Assert.IsTrue(origin.Transcript.Contains("X-Forwarded-For: 127.0.0.1", StringComparison.Ordinal), origin.Transcript);
        Assert.AreEqual(1, sink.Records.Count);
        Assert.AreEqual(204, sink.Records[0].StatusCode);
        Assert.AreEqual("GET", sink.Records[0].Method);
        Assert.AreEqual("all", sink.Records[0].RouteId);
        Assert.AreEqual("a", sink.Records[0].DestinationId);
        Assert.AreEqual("127.0.0.1", sink.Records[0].ClientIp);
    }

    [TestMethod]
    public async Task DualListen_AppendsAltSvcOnCoalescedAndStreamedResponses_AndKeepsTheOriginValue()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        origin.Enqueue("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\nping\r\n0\r\n\r\n");
        origin.Enqueue("HTTP/1.1 204 No Content\r\nAlt-Svc: h3=\":9\"; ma=1\r\n\r\n");
        origin.Start();

        var frames = new RecordingStream();
        await using var harness = FastHarness.Start(origin.Port, frameCapture: frames);
        var endpoint = (TransparentProxyEndPoint)harness.State.SessionlessH2H1!.EndPoint;
#pragma warning disable TWP001
        endpoint.EnableHttp3 = true;
#pragma warning restore TWP001
        var advertised = endpoint.ClientAltSvcValue;

        await DrainFast(harness, 1);
        await DrainFast(harness, 3);
        await WaitForEndStreamAsync(frames, 1, 3);
        var injected = frames.ToArray();
        var injectedText = Encoding.ASCII.GetString(injected);
        Assert.IsTrue(injectedText.Contains("alt-svc", StringComparison.Ordinal), injectedText);
        var advertisedHits = CountOf(injectedText, advertised);
        Assert.IsTrue(advertisedHits >= 2, injectedText);

        await DrainFast(harness, 5);
        await WaitForEndStreamAsync(frames, 1, 3, 5);
        var all = Encoding.ASCII.GetString(frames.ToArray());
        Assert.AreEqual(advertisedHits, CountOf(all, advertised), all);
        Assert.IsTrue(all.Contains("h3=\":9\"; ma=1", StringComparison.Ordinal), all);
    }

    [TestMethod]
    public async Task HeadAndInterimResponses_LeaveTheCoalescedPathAndDrainTheOrigin()
    {
        await using var origin = new ScriptedOrigin { KeepOpen = true };
        origin.Enqueue("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping");
        origin.Enqueue("HTTP/1.1 103 Early Hints\r\nLink: </a>\r\n\r\nHTTP/1.1 204 No Content\r\nContent-Length: 3\r\n\r\nxyz");
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        var before = H2H1SessionlessFastPath.FastRequests;

        var head = harness.Try(Encode(
            (":method", "HEAD"), (":scheme", "https"), (":path", "/meta"), (":authority", "localhost")), 1, true);
        Assert.IsNotNull(head);
        await head!;
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await DrainFast(harness, 3);
        Assert.IsTrue(H2H1SessionlessFastPath.FastRequests >= before + 2);
        Assert.IsTrue(origin.Transcript.Contains("HEAD /meta HTTP/1.1", StringComparison.Ordinal), origin.Transcript);
    }

    [TestMethod]
    public async Task ChunkedPost_OriginClosesBeforeTheResponse_FinishesTheDuplex()
    {
        await using var origin = new ScriptedOrigin { DropNextResponse = true };
        origin.Start();
        await using var harness = FastHarness.Start(origin.Port);
        var started = harness.Try(Encode(
            (":method", "POST"), (":scheme", "https"), (":path", "/drop"), (":authority", "localhost")), 1, false);
        Assert.IsNotNull(started);
        var body = await WaitForInboundBody(harness, 1);
        Assert.IsTrue(body.IsStreaming);
        Assert.IsTrue(body.TryAppend("ping"u8, true));
        await harness.State.PendingSynthetics.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, origin.Accepted);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        var from = 0;
        while ((from = text.IndexOf(value, from, StringComparison.Ordinal)) >= 0)
        {
            count++;
            from += value.Length;
        }

        return count;
    }

    private static async Task WaitForEndStreamAsync(RecordingStream capture, params int[] streamIds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!EndedStreams(capture.ToArray(), streamIds))
        {
            if (DateTime.UtcNow >= deadline)
                Assert.Fail("timed out waiting for END_STREAM on HTTP/2 streams " + string.Join(", ", streamIds));
            await Task.Delay(10);
        }
    }

    private static bool EndedStreams(byte[] wire, int[] streamIds)
    {
        var remaining = new HashSet<int>(streamIds);
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var length = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + length > wire.Length)
                break;
            if ((wire[offset + 4] & (byte)Http2FrameFlag.EndStream) != 0)
            {
                var streamId = ((wire[offset + 5] & 0x7f) << 24) | (wire[offset + 6] << 16)
                    | (wire[offset + 7] << 8) | wire[offset + 8];
                remaining.Remove(streamId);
            }

            offset += 9 + length;
        }

        return remaining.Count == 0;
    }

    private static async Task<H2H1InboundBody> WaitForInboundBody(FastHarness harness, int streamId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (harness.State.Streams.TryGetValue(streamId, out var state) && state.SessionlessBody != null)
                return state.SessionlessBody;
            await Task.Delay(10);
        }

        Assert.Fail("session-less inbound body was not registered for stream " + streamId);
        return null!;
    }

    private sealed class RecordingSink : ILiteAccessLogSink
    {
        public List<LiteAccessLogRecord> Records { get; } = new();

        public void Record(in LiteAccessLogRecord record)
        {
            lock (Records)
                Records.Add(record);
        }
    }

    private sealed class FrameWriteStallStream : Stream
    {
        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WriteStarted => _started.Task;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class RecordingStream : Stream
    {
        private readonly MemoryStream _bytes = new();
        public List<int> Lengths { get; } = new();

        public byte[] ToArray()
        {
            lock (Lengths)
                return _bytes.ToArray();
        }

        public override bool CanRead => false;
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

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (Lengths)
            {
                Lengths.Add(count);
                _bytes.Write(buffer, offset, count);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (Lengths)
            {
                Lengths.Add(buffer.Length);
                _bytes.Write(buffer.Span);
            }

            return default;
        }
    }

    /// <summary>Records writes after the first one is released by a gate, so an inline write can be held.</summary>
    private sealed class GatedWriteStream : Stream
    {
        private readonly Task _gate;
        private int _writeCount;
        private long _totalBytes;

        public GatedWriteStream(Task gate) => _gate = gate;

        public TaskCompletionSource FirstWriteParked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int WriteCount => Volatile.Read(ref _writeCount);

        public long TotalBytes => Volatile.Read(ref _totalBytes);

        public override bool CanRead => false;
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

        public override void Write(byte[] buffer, int offset, int count) =>
            Interlocked.Add(ref _totalBytes, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            FirstWriteParked.TrySetResult();
            await _gate.ConfigureAwait(false);
            Interlocked.Increment(ref _writeCount);
            Interlocked.Add(ref _totalBytes, buffer.Length);
        }
    }

    private sealed class FastHarness : IAsyncDisposable
    {
        private readonly ProxyServer _proxy;
        private readonly CancellationTokenSource _cts;
        private readonly Http2FrameWriter _writer;
        public Http2ConnectionState State { get; }
        public Http2FrameWriter Writer => _writer;

        private FastHarness(ProxyServer proxy, Http2ConnectionState state, Http2FrameWriter writer,
            CancellationTokenSource cts)
        {
            _proxy = proxy;
            State = state;
            _writer = writer;
            _cts = cts;
        }

        public static FastHarness Start(int port, bool settingsRelayed = true, Action<ProxyServer>? configure = null, Stream? frameCapture = null)
        {
            var proxy = new ProxyServer();
            configure?.Invoke(proxy);
            var endPoint = ForwardEndPoint(port);
            var connection = new QuicClientConnection(
                proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
            var cts = new CancellationTokenSource();
            var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
            var context = H2H1SessionlessFastPath.CreateContext(proxy, endPoint, clientStream, "127.0.0.1", port, null, null);
            var state = new Http2ConnectionState(1, cts);
            if (settingsRelayed)
                state.ServerSettingsRelayed.TrySetResult(true);
            state.SessionlessH2H1 = context;
            var writer = new Http2FrameWriter(frameCapture ?? Stream.Null);
            state.ClientFrameWriter = writer;
            return new FastHarness(proxy, state, writer, cts);
        }

        public async Task FlushFrames()
        {
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (_writer.PendingFrameCount > 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);
        }

        public Task? Try(byte[] block, int streamId, bool endStream, Decoder? decoder = null, bool isClient = true)
        {
            decoder ??= new Decoder(64 * 1024, 4096);
            return H2H1SessionlessFastPath.TryStart(
                State, Stream.Null, new NullOriginStream(_cts.Token), isClient, _cts.Token, decoder, NullLogger.Instance,
                new ConcurrentDictionary<int, byte>(),
                () => new SessionEventArgs(_proxy, State.SessionlessH2H1!.EndPoint, State.SessionlessH2H1.ClientStream, null, _cts),
                (_, _) => Task.CompletedTask,
                false, streamId, block, endStream, null, out var task)
                ? task
                : null;
        }

        public void Cancel() => _cts.Cancel();

        public async ValueTask DisposeAsync()
        {
            await _writer.DisposeAsync();
            _cts.Dispose();
            _proxy.Dispose();
        }
    }

    private sealed class ScriptedOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<byte[]> _responses = new();
        private CancellationTokenSource? _cts;
        private Task? _loop;
        public int Port { get; private set; }

        public int Accepted { get; private set; }

        private readonly StringBuilder _transcript = new();

        public string Transcript
        {
            get
            {
                lock (_transcript)
                    return _transcript.ToString();
            }
        }

        public void Enqueue(string response) => _responses.Enqueue(Encoding.ASCII.GetBytes(response));

        public bool KeepOpen { get; set; }

        /// <summary>Reads the declared Content-Length body before answering, so a streamed upload is observed.</summary>
        public bool ReadContentLengthBody { get; set; }

        public TaskCompletionSource<bool> FirstBodyBytes { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> FullBodyReceived { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int BodyBytes { get; private set; }

        /// <summary>Held after the request arrives so the runner's read parks instead of completing inline.</summary>
        public Task? PauseAfterRequest { get; set; }

        /// <summary>Held after a response is written, before the next request is read.</summary>
        public Task? HoldBeforeNextRead { get; set; }

        private TcpClient? _current;

        public void ShrinkReceiveBuffer()
        {
            if (_current != null)
                _current.ReceiveBufferSize = 1;
        }

        public void CloseCurrent() => _current?.Close();

        /// <summary>Closes the accepted socket before a response is written, once.</summary>
        public bool DropNextResponse { get; set; }

        /// <summary>
        /// When set, a response is written head first and body after this delay, so the origin buffer holds no body bytes
        /// at the moment the proxy decides whether the head can join the first DATA frame.
        /// </summary>
        public TimeSpan? SplitHeadFromBody { get; set; }

        public void Start()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _loop = AcceptAsync(_cts.Token);
        }

        private async Task AcceptAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(token);
                    Accepted++;
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    break;
                }

                using (client)
                using (var stream = client.GetStream())
                {
                    _current = client;
                    var buffer = new byte[4096];
                    try
                    {
                    while (!token.IsCancellationRequested)
                    {
                        var got = 0;
                        var headerEnd = -1;
                        while (true)
                        {
                            var n = await stream.ReadAsync(buffer.AsMemory(got), token);
                            if (n == 0)
                            {
                                got = -1;
                                break;
                            }
                            got += n;
                            headerEnd = Encoding.ASCII.GetString(buffer, 0, got)
                                .IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            if (headerEnd >= 0)
                                break;
                        }

                        if (got < 0)
                            break;
                        lock (_transcript)
                            _transcript.Append(Encoding.ASCII.GetString(buffer, 0, got));
                        if (ReadContentLengthBody)
                        {
                            var headerLength = headerEnd + 4;
                            var contentLength = ParseContentLength(Encoding.ASCII.GetString(buffer, 0, headerLength));
                            var bodyRead = got - headerLength;
                            if (bodyRead > 0)
                                FirstBodyBytes.TrySetResult(true);
                            while (bodyRead < contentLength)
                            {
                                var want = Math.Min(buffer.Length, contentLength - bodyRead);
                                var n = await stream.ReadAsync(buffer.AsMemory(0, want), token);
                                if (n == 0)
                                    break;
                                bodyRead += n;
                                lock (_transcript)
                                    _transcript.Append(Encoding.ASCII.GetString(buffer, 0, n));
                                FirstBodyBytes.TrySetResult(true);
                            }

                            BodyBytes = bodyRead;
                            if (bodyRead >= contentLength)
                                FullBodyReceived.TrySetResult(true);
                        }

                        if (PauseAfterRequest != null)
                            await PauseAfterRequest.WaitAsync(token);
                        if (DropNextResponse)
                        {
                            DropNextResponse = false;
                            break;
                        }

                        if (_responses.TryDequeue(out var response))
                        {
                            if (SplitHeadFromBody is TimeSpan split && response.Length > 0)
                            {
                                var headEnd = Encoding.ASCII.GetString(response)
                                    .IndexOf("\r\n\r\n", StringComparison.Ordinal);
                                if (headEnd >= 0)
                                {
                                    var boundary = headEnd + 4;
                                    await stream.WriteAsync(response.AsMemory(0, boundary), token);
                                    await stream.FlushAsync(token);
                                    await Task.Delay(split, token);
                                    await stream.WriteAsync(response.AsMemory(boundary), token);
                                }
                                else
                                {
                                    await stream.WriteAsync(response, token);
                                }
                            }
                            else
                            {
                                await stream.WriteAsync(response, token);
                            }
                        }
                        if (!KeepOpen)
                            break;
                        if (HoldBeforeNextRead != null)
                        {
                            var hold = HoldBeforeNextRead;
                            HoldBeforeNextRead = null;
                            await hold.WaitAsync(token);
                        }
                    }
                    }
                    catch (Exception) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (IOException)
                    {
                    }
                    catch (SocketException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        private static int ParseContentLength(string headers)
        {
            foreach (var line in headers.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), out var length))
                    return length;
            }

            return 0;
        }

        public async ValueTask DisposeAsync()
        {
            _cts?.Cancel();
            _listener.Stop();
            if (_loop != null)
            {
                try { await _loop; }
                catch (OperationCanceledException) { }
            }

            _cts?.Dispose();
        }
    }

    private sealed class NopMiddleware : IProxyMiddleware
    {
        public ValueTask InvokeAsync(ProxyMiddlewareContext context, ProxyMiddlewareDelegate next, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class SessionMiddleware : IProxyMiddleware, IRequiresSessionPathMiddleware
    {
        public ValueTask InvokeAsync(ProxyMiddlewareContext context, ProxyMiddlewareDelegate next, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
