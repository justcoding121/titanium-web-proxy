using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using HpackDecoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers the inline inbound request-body state machine on <see cref="H2H1InlineConnectionState" />:
///     HEADERS with and without END_STREAM, Content-Length and chunked forwarding to a fake origin sink,
///     connection and stream receive WINDOW_UPDATE emission, RFC 9112 / RFC 9113 framing and smuggling
///     rejection, inline Expect: 100-continue, and CONNECT refusal. All frames are byte buffers; no sockets.
/// </summary>
[TestClass]
public class H2H1InlineRequestBodyTests
{
    private sealed class RecordingControlSink : IH2H1InlineControlSink
    {
        internal List<byte[]> Frames { get; } = new();

        public void WriteControlFrame(ReadOnlySpan<byte> frame) => Frames.Add(frame.ToArray());
    }

    private sealed class FakeOriginSink : IH2H1InlineOriginSink
    {
        private readonly List<byte> bytes = new();

        public void Write(ReadOnlySpan<byte> data)
        {
            for (var i = 0; i < data.Length; i++)
                bytes.Add(data[i]);
        }

        internal byte[] Bytes => bytes.ToArray();

        internal string Text => Encoding.ASCII.GetString(Bytes);
    }

    private sealed class Harness : IDisposable
    {
        internal Harness(int maxConcurrentStreams = 8)
        {
            State = new H2H1InlineConnectionState(Control, maxConcurrentStreams,
                H2H1InlineConnectionState.BufferBytes, OpenOrigin);
        }

        internal RecordingControlSink Control { get; } = new();

        internal Dictionary<int, FakeOriginSink> Origins { get; } = new();

        internal H2H1InlineConnectionState State { get; }

        internal FakeOriginSink Origin(int streamId)
        {
            if (!Origins.TryGetValue(streamId, out var sink))
            {
                sink = new FakeOriginSink();
                Origins[streamId] = sink;
            }

            return sink;
        }

        internal void FeedPreface()
        {
            State.Feed(H2H1InlineConnectionState.ClientPreface);
            Control.Frames.Clear();
        }

        private IH2H1InlineOriginSink OpenOrigin(int streamId) => Origin(streamId);

        public void Dispose() => State.Dispose();
    }

    private sealed class RecordingListener : IHeaderListener
    {
        internal List<(string Name, string Value)> Headers { get; } = new();

        public bool RetainsHeaderBuffers => false;

        public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
            Headers.Add((Encoding.ASCII.GetString(name.Span), Encoding.ASCII.GetString(value.Span)));
    }

    private static byte[] Encode(params (string Name, string Value)[] headers)
    {
        var encoder = new HpackEncoder(4096);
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

    private static byte[] Frame(Http2FrameType type, Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];
        Http2FrameHeader.Write(frame, payload.Length, type, flags, streamId);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static byte[] HeaderFrame(int streamId, Http2FrameFlag flags, params (string Name, string Value)[] headers) =>
        Frame(Http2FrameType.Headers, flags, streamId, Encode(headers));

    private static byte[] DataFrame(int streamId, Http2FrameFlag flags, string payload) =>
        Frame(Http2FrameType.Data, flags, streamId, Encoding.ASCII.GetBytes(payload));

    private static (Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload) ParseFrame(byte[] frame)
    {
        Assert.IsTrue(frame.Length >= 9, "Every control frame must carry a 9-byte header.");
        var length = (frame[0] << 16) | (frame[1] << 8) | frame[2];
        Assert.AreEqual(frame.Length - 9, length, "Frame length must match the payload.");
        var streamId = ((frame[5] & 0x7f) << 24) | (frame[6] << 16) | (frame[7] << 8) | frame[8];
        return ((Http2FrameType)frame[3], (Http2FrameFlag)frame[4], streamId, frame[9..]);
    }

    private static void AssertRstStream(byte[] frame, int expectedStreamId, Http2ErrorCode expectedError)
    {
        var parsed = ParseFrame(frame);
        Assert.AreEqual(Http2FrameType.RstStream, parsed.Type);
        Assert.AreEqual(expectedStreamId, parsed.StreamId);
        Assert.AreEqual(4, parsed.Payload.Length);
        Assert.AreEqual((uint)expectedError, BinaryPrimitives.ReadUInt32BigEndian(parsed.Payload));
    }

    private static void AssertWindowUpdate(byte[] frame, int expectedStreamId, int expectedIncrement)
    {
        var parsed = ParseFrame(frame);
        Assert.AreEqual(Http2FrameType.WindowUpdate, parsed.Type);
        Assert.AreEqual(expectedStreamId, parsed.StreamId);
        Assert.AreEqual(4, parsed.Payload.Length);
        Assert.AreEqual(expectedIncrement, (int)BinaryPrimitives.ReadUInt32BigEndian(parsed.Payload));
    }

    private static List<(string Name, string Value)> DecodeHeadersFrame(byte[] frame)
    {
        var parsed = ParseFrame(frame);
        Assert.AreEqual(Http2FrameType.Headers, parsed.Type);
        var decoder = new HpackDecoder(64 * 1024, 4096);
        var listener = new RecordingListener();
        decoder.Decode(parsed.Payload, listener);
        Assert.IsFalse(decoder.EndHeaderBlock(), "Interim HEADERS must carry a complete HPACK block.");
        return listener.Headers;
    }

    [TestMethod]
    public void HeadersWithEndStream_BodylessRequest_WritesHeadOnly()
    {
        using var harness = new Harness();
        harness.FeedPreface();

        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            (":method", "GET"), (":scheme", "https"), (":path", "/status"),
            (":authority", "example.test"), ("user-agent", "inline-test")));

        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual(0, harness.Control.Frames.Count, "A bodyless request emits no interim or WINDOW_UPDATE frames.");
        Assert.AreEqual("GET /status HTTP/1.1\r\nHost: example.test\r\nuser-agent: inline-test\r\n\r\n",
            harness.Origin(1).Text);
        Assert.IsTrue(harness.State.TryGetRequestBody(1, out var body));
        Assert.AreEqual(H2H1InlineBodyMode.Bodyless, body.Mode);
        Assert.IsTrue(body.IsComplete);
        Assert.IsFalse(harness.Origin(1).Text.Contains("Transfer-Encoding", StringComparison.Ordinal));
    }

    [TestMethod]
    public void HeadersWithoutEndStream_ContentLength_StreamsBodyExactly()
    {
        using var harness = new Harness();
        harness.FeedPreface();

        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
            (":method", "POST"), (":scheme", "https"), (":path", "/upload"),
            (":authority", "example.test"), ("content-length", "11")));

        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual("POST /upload HTTP/1.1\r\nHost: example.test\r\ncontent-length: 11\r\n\r\n",
            harness.Origin(1).Text);
        Assert.IsTrue(harness.State.TryGetRequestBody(1, out var body));
        Assert.AreEqual(H2H1InlineBodyMode.ContentLength, body.Mode);
        Assert.AreEqual(11L, body.Remaining);
        Assert.IsFalse(body.IsComplete);
        Assert.IsFalse(harness.Origin(1).Text.Contains("Transfer-Encoding", StringComparison.Ordinal));

        harness.State.Feed(DataFrame(1, (Http2FrameFlag)0, "hello "));
        Assert.IsFalse(body.IsComplete);
        Assert.AreEqual(5L, body.Remaining);
        Assert.AreEqual(2, harness.Control.Frames.Count, "Each consumed DATA frame sends a connection and stream WINDOW_UPDATE.");
        AssertWindowUpdate(harness.Control.Frames[0], 0, 6);
        AssertWindowUpdate(harness.Control.Frames[1], 1, 6);
        harness.Control.Frames.Clear();

        harness.State.Feed(DataFrame(1, Http2FrameFlag.EndStream, "world"));
        Assert.IsTrue(body.IsComplete);
        Assert.AreEqual(0L, body.Remaining);
        Assert.AreEqual(2, harness.Control.Frames.Count);
        AssertWindowUpdate(harness.Control.Frames[0], 0, 5);
        AssertWindowUpdate(harness.Control.Frames[1], 1, 5);
        Assert.AreEqual("POST /upload HTTP/1.1\r\nHost: example.test\r\ncontent-length: 11\r\n\r\nhello world",
            harness.Origin(1).Text);
        Assert.IsFalse(harness.State.IsFailed);
    }

    [TestMethod]
    public void HeadersWithoutContentLength_ChunkedMode_FramesChunksAndTerminator()
    {
        using var harness = new Harness();
        harness.FeedPreface();

        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
            (":method", "POST"), (":scheme", "https"), (":path", "/chunked"), (":authority", "example.test")));

        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual("POST /chunked HTTP/1.1\r\nHost: example.test\r\nTransfer-Encoding: chunked\r\n\r\n",
            harness.Origin(1).Text);
        Assert.IsTrue(harness.State.TryGetRequestBody(1, out var body));
        Assert.AreEqual(H2H1InlineBodyMode.Chunked, body.Mode);
        Assert.IsTrue(body.IsChunked);

        harness.State.Feed(DataFrame(1, (Http2FrameFlag)0, "Wiki"));
        Assert.AreEqual("POST /chunked HTTP/1.1\r\nHost: example.test\r\nTransfer-Encoding: chunked\r\n\r\n4\r\nWiki\r\n",
            harness.Origin(1).Text);
        Assert.AreEqual(2, harness.Control.Frames.Count);
        AssertWindowUpdate(harness.Control.Frames[0], 0, 4);
        AssertWindowUpdate(harness.Control.Frames[1], 1, 4);
        harness.Control.Frames.Clear();

        harness.State.Feed(DataFrame(1, Http2FrameFlag.EndStream, "pedia"));
        Assert.IsTrue(body.IsComplete);
        Assert.AreEqual(
            "POST /chunked HTTP/1.1\r\nHost: example.test\r\nTransfer-Encoding: chunked\r\n\r\n4\r\nWiki\r\n5\r\npedia\r\n0\r\n\r\n",
            harness.Origin(1).Text);
        Assert.AreEqual(2, harness.Control.Frames.Count);
        AssertWindowUpdate(harness.Control.Frames[0], 0, 5);
        AssertWindowUpdate(harness.Control.Frames[1], 1, 5);
        Assert.IsFalse(harness.State.IsFailed);
    }

    [TestMethod]
    public void ChunkedData_EndStreamWithEmptyPayload_WritesTerminatorOnly()
    {
        using var harness = new Harness();
        harness.FeedPreface();
        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
            (":method", "POST"), (":scheme", "https"), (":path", "/empty"), (":authority", "example.test")));

        harness.State.Feed(Frame(Http2FrameType.Data, Http2FrameFlag.EndStream, 1, ReadOnlySpan<byte>.Empty));

        Assert.IsTrue(harness.State.TryGetRequestBody(1, out var body));
        Assert.IsTrue(body.IsComplete);
        Assert.AreEqual("POST /empty HTTP/1.1\r\nHost: example.test\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n",
            harness.Origin(1).Text);
        Assert.AreEqual(0, harness.Control.Frames.Count, "An empty DATA frame consumes no flow-control credit.");
    }

    [TestMethod]
    public void DataConsumed_EmitsConnectionAndStreamWindowUpdates()
    {
        using var harness = new Harness();
        harness.FeedPreface();
        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
            (":method", "POST"), (":scheme", "https"), (":path", "/flow"), (":authority", "example.test"),
            ("content-length", "10")));

        harness.State.Feed(DataFrame(1, (Http2FrameFlag)0, "abcd"));
        Assert.AreEqual(2, harness.Control.Frames.Count);
        AssertWindowUpdate(harness.Control.Frames[0], 0, 4);
        AssertWindowUpdate(harness.Control.Frames[1], 1, 4);
        harness.Control.Frames.Clear();

        harness.State.Feed(DataFrame(1, Http2FrameFlag.EndStream, "efghij"));
        Assert.AreEqual(2, harness.Control.Frames.Count);
        AssertWindowUpdate(harness.Control.Frames[0], 0, 6);
        AssertWindowUpdate(harness.Control.Frames[1], 1, 6);
        Assert.AreEqual("POST /flow HTTP/1.1\r\nHost: example.test\r\ncontent-length: 10\r\n\r\nabcdefghij",
            harness.Origin(1).Text);
    }

    [TestMethod]
    public void HeaderSmugglingAndIllegalHeaders_ResetTheStreamWithoutOriginHead()
    {
        var cases = new (string Name, (string Name, string Value)[] Headers)[]
        {
            ("content-length-plus-transfer-encoding",
                new[] { (":method", "POST"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("content-length", "5"), ("transfer-encoding", "chunked") }),
            ("transfer-encoding-only",
                new[] { (":method", "POST"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("transfer-encoding", "chunked") }),
            ("connection-specific-connection",
                new[] { (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("connection", "keep-alive") }),
            ("connection-specific-upgrade",
                new[] { (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("upgrade", "websocket") }),
            ("uppercase-field-name",
                new[] { (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("Content-Length", "5") }),
            ("duplicate-content-length",
                new[] { (":method", "POST"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("content-length", "5"), ("content-length", "5") }),
            ("invalid-content-length",
                new[] { (":method", "POST"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("content-length", "5, 5") }),
            ("te-not-trailers",
                new[] { (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("te", "gzip") }),
            ("missing-path",
                new[] { (":method", "GET"), (":scheme", "https"), (":authority", "example.test") }),
            ("missing-method",
                new[] { (":scheme", "https"), (":path", "/"), (":authority", "example.test") }),
            ("missing-scheme",
                new[] { (":method", "GET"), (":path", "/"), (":authority", "example.test") }),
            ("invalid-scheme",
                new[] { (":method", "GET"), (":scheme", "ftp"), (":path", "/"), (":authority", "example.test") }),
            ("duplicate-method",
                new[] { (":method", "GET"), (":method", "POST"), (":scheme", "https"), (":path", "/"),
                    (":authority", "example.test") }),
            ("pseudo-after-regular",
                new[] { (":method", "GET"), (":scheme", "https"), ("x-first", "1"), (":path", "/"),
                    (":authority", "example.test") }),
            ("unknown-pseudo",
                new[] { (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    (":unknown", "1") }),
            ("invalid-header-token",
                new[] { (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("bad header", "1") }),
            ("header-value-control-byte",
                new[] { (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                    ("x-bad", "a\r\nb") })
        };

        foreach (var (name, headers) in cases)
        {
            using var harness = new Harness();
            harness.FeedPreface();

            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders, headers));

            Assert.IsFalse(harness.State.IsFailed, name);
            Assert.AreEqual(1, harness.Control.Frames.Count, name);
            AssertRstStream(harness.Control.Frames[0], 1, Http2ErrorCode.ProtocolError);
            Assert.AreEqual(0, harness.Origin(1).Bytes.Length, name + ": no origin head may be written for a rejected request.");
            Assert.IsFalse(harness.State.TryGetRequestBody(1, out _), name);
            Assert.AreEqual(0, harness.State.Admission.ActiveStreams, name);
        }
    }

    [TestMethod]
    public void DataContentLengthMismatch_ResetsTheStream()
    {
        using (var harness = new Harness())
        {
            harness.FeedPreface();
            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
                (":method", "POST"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                ("content-length", "4")));

            harness.State.Feed(DataFrame(1, Http2FrameFlag.EndStream, "toolong"));

            Assert.IsFalse(harness.State.IsFailed);
            Assert.AreEqual(1, harness.Control.Frames.Count);
            AssertRstStream(harness.Control.Frames[0], 1, Http2ErrorCode.ProtocolError);
            Assert.AreEqual(0, harness.State.Admission.ActiveStreams);
        }

        using (var harness = new Harness())
        {
            harness.FeedPreface();
            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
                (":method", "POST"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
                ("content-length", "4")));

            harness.State.Feed(DataFrame(1, Http2FrameFlag.EndStream, "ab"));

            Assert.IsFalse(harness.State.IsFailed);
            Assert.AreEqual(1, harness.Control.Frames.Count);
            AssertRstStream(harness.Control.Frames[0], 1, Http2ErrorCode.ProtocolError);
            Assert.AreEqual("POST / HTTP/1.1\r\nHost: example.test\r\ncontent-length: 4\r\n\r\n",
                harness.Origin(1).Text, "The early end must not write a partial body.");
            Assert.AreEqual(0, harness.State.Admission.ActiveStreams);
        }
    }

    [TestMethod]
    public void DataOnCompletedOrUnknownStream_IsRejected()
    {
        using (var harness = new Harness())
        {
            harness.FeedPreface();
            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
                (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test")));

            harness.State.Feed(DataFrame(1, (Http2FrameFlag)0, "late"));

            Assert.IsFalse(harness.State.IsFailed);
            Assert.AreEqual(1, harness.Control.Frames.Count);
            AssertRstStream(harness.Control.Frames[0], 1, Http2ErrorCode.StreamClosed);
        }

        using (var harness = new Harness())
        {
            harness.FeedPreface();

            harness.State.Feed(DataFrame(3, (Http2FrameFlag)0, "idle"));

            Assert.IsTrue(harness.State.IsFailed);
            Assert.AreEqual(Http2ErrorCode.ProtocolError, harness.State.FailureErrorCode);
        }
    }

    [TestMethod]
    public void ChunkedTrailers_ValidEmitsTrailerBlock_InvalidIsRejected()
    {
        using (var harness = new Harness())
        {
            harness.FeedPreface();
            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
                (":method", "POST"), (":scheme", "https"), (":path", "/trail"), (":authority", "example.test")));
            harness.State.Feed(DataFrame(1, (Http2FrameFlag)0, "Hi"));

            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
                ("x-checksum", "abc")));

            Assert.IsFalse(harness.State.IsFailed);
            Assert.IsTrue(harness.State.TryGetRequestBody(1, out var body));
            Assert.IsTrue(body.IsComplete);
            Assert.AreEqual("POST /trail HTTP/1.1\r\nHost: example.test\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nHi\r\n0\r\nx-checksum: abc\r\n\r\n",
                harness.Origin(1).Text);
        }

        var invalidTrailerCases = new (string Name, (string Name, string Value)[] Headers, bool EndStream)[]
        {
            ("pseudo-in-trailer", new[] { ("x-ok", "1"), (":path", "/") }, true),
            ("content-length-in-trailer", new[] { ("content-length", "2") }, true),
            ("trailer-without-end-stream", new[] { ("x-ok", "1") }, false)
        };

        foreach (var (name, headers, endStream) in invalidTrailerCases)
        {
            using var harness = new Harness();
            harness.FeedPreface();
            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
                (":method", "POST"), (":scheme", "https"), (":path", "/trail"), (":authority", "example.test")));
            harness.State.Feed(DataFrame(1, (Http2FrameFlag)0, "Hi"));
            harness.Control.Frames.Clear();

            var flags = Http2FrameFlag.EndHeaders | (endStream ? Http2FrameFlag.EndStream : 0);
            harness.State.Feed(HeaderFrame(1, flags, headers));

            Assert.IsFalse(harness.State.IsFailed, name);
            Assert.AreEqual(1, harness.Control.Frames.Count, name);
            AssertRstStream(harness.Control.Frames[0], 1, Http2ErrorCode.ProtocolError);
            Assert.AreEqual(0, harness.State.Admission.ActiveStreams, name);
        }

        using (var harness = new Harness())
        {
            harness.FeedPreface();
            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
                (":method", "POST"), (":scheme", "https"), (":path", "/cl"), (":authority", "example.test"),
                ("content-length", "2")));
            harness.State.Feed(DataFrame(1, (Http2FrameFlag)0, "Hi"));
            harness.Control.Frames.Clear();

            harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
                ("x-trailer", "1")));

            Assert.IsFalse(harness.State.IsFailed);
            Assert.AreEqual(1, harness.Control.Frames.Count);
            AssertRstStream(harness.Control.Frames[0], 1, Http2ErrorCode.ProtocolError);
        }
    }

    [TestMethod]
    public void ExpectContinue_EmitsInterimHeadersWithoutEndStreamThenStreamsBody()
    {
        using var harness = new Harness();
        harness.FeedPreface();

        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders,
            (":method", "POST"), (":scheme", "https"), (":path", "/expect"), (":authority", "example.test"),
            ("content-length", "4"), ("expect", "100-continue")));

        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual(1, harness.Control.Frames.Count, "Expect: 100-continue emits one interim HEADERS frame.");
        var parsed = ParseFrame(harness.Control.Frames[0]);
        Assert.AreEqual(Http2FrameType.Headers, parsed.Type);
        Assert.AreEqual(1, parsed.StreamId);
        Assert.AreEqual(Http2FrameFlag.EndHeaders, parsed.Flags, "Interim 100 HEADERS must not set END_STREAM.");
        var interimHeaders = DecodeHeadersFrame(harness.Control.Frames[0]);
        Assert.AreEqual(1, interimHeaders.Count);
        Assert.AreEqual((":status", "100"), interimHeaders[0]);
        Assert.AreEqual("POST /expect HTTP/1.1\r\nHost: example.test\r\ncontent-length: 4\r\n\r\n",
            harness.Origin(1).Text, "The handled Expect header must not be forwarded to the origin.");
        harness.Control.Frames.Clear();

        harness.State.Feed(DataFrame(1, Http2FrameFlag.EndStream, "body"));

        Assert.IsTrue(harness.State.TryGetRequestBody(1, out var body));
        Assert.IsTrue(body.IsComplete);
        Assert.AreEqual("POST /expect HTTP/1.1\r\nHost: example.test\r\ncontent-length: 4\r\n\r\nbody",
            harness.Origin(1).Text);
        Assert.AreEqual(2, harness.Control.Frames.Count, "After the interim 100 only the two WINDOW_UPDATE frames follow.");
        AssertWindowUpdate(harness.Control.Frames[0], 0, 4);
        AssertWindowUpdate(harness.Control.Frames[1], 1, 4);
        Assert.IsFalse(harness.State.IsFailed);
    }

    [TestMethod]
    public void ExpectContinue_OnBodylessHeaders_DoesNotEmitInterim()
    {
        using var harness = new Harness();
        harness.FeedPreface();

        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            (":method", "GET"), (":scheme", "https"), (":path", "/"), (":authority", "example.test"),
            ("expect", "100-continue")));

        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual(0, harness.Control.Frames.Count);
        Assert.IsTrue(harness.State.TryGetRequestBody(1, out var body));
        Assert.AreEqual(H2H1InlineBodyMode.Bodyless, body.Mode);
    }

    [TestMethod]
    public void Connect_IsStillRefusedWithRefusedStream()
    {
        using var harness = new Harness();
        harness.FeedPreface();

        harness.State.Feed(HeaderFrame(1, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            (":method", "CONNECT"), (":authority", "example.test:443")));

        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual(1, harness.Control.Frames.Count);
        AssertRstStream(harness.Control.Frames[0], 1, Http2ErrorCode.RefusedStream);
        Assert.AreEqual(0, harness.State.Admission.ActiveStreams);
        Assert.AreEqual(0, harness.State.Flow.TrackedStreamCount);
        Assert.AreEqual(0, harness.Origin(1).Bytes.Length);
    }

    [TestMethod]
    public void HeadersSplitAcrossContinuation_IsDecodedAndApplied()
    {
        using var harness = new Harness();
        harness.FeedPreface();
        var block = Encode((":method", "POST"), (":scheme", "https"), (":path", "/split"),
            (":authority", "example.test"), ("content-length", "3"));
        var splitAt = block.Length / 2;

        harness.State.Feed(Frame(Http2FrameType.Headers, Http2FrameFlag.EndHeaders & ~Http2FrameFlag.EndHeaders, 1,
            block.AsSpan(0, splitAt)));
        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual(0, harness.Origin(1).Bytes.Length, "The head must not be written before END_HEADERS.");

        harness.State.Feed(Frame(Http2FrameType.Continuation, Http2FrameFlag.EndHeaders, 1, block.AsSpan(splitAt)));
        Assert.IsFalse(harness.State.IsFailed);
        Assert.AreEqual("POST /split HTTP/1.1\r\nHost: example.test\r\ncontent-length: 3\r\n\r\n",
            harness.Origin(1).Text);

        harness.State.Feed(DataFrame(1, Http2FrameFlag.EndStream, "abc"));
        Assert.AreEqual("POST /split HTTP/1.1\r\nHost: example.test\r\ncontent-length: 3\r\n\r\nabc",
            harness.Origin(1).Text);
    }
}
