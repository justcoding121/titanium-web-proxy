using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using HpackDecoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers the <see cref="H2H1InlineLoop" /> skeleton: a bodyless GET written to the pinned h1c origin and
///     a single coalesced Content-Length response framed back as H2 HEADERS plus DATA, origin EAGAIN
///     pause/resume through interest bits, flow-blocked origin read pause/resume on WINDOW_UPDATE, and
///     rejection of a response larger than the 64 KiB inline limit. Fake descriptors only; no sockets.
/// </summary>
[TestClass]
public class H2H1InlineLoopTests
{
    private static readonly byte[] OriginAddress = new byte[H1InlineNative.SockAddrInBytes];

    private sealed class FakeDialOps : IH2H1InlineOriginDialOps
    {
        internal List<string> Calls { get; } = new();

        internal List<int> Closed { get; } = new();

        internal int NextSocket { get; set; } = 7;

        internal bool IncrementNextSocket { get; set; }

        internal int ConnectResult { get; set; } = -1;

        internal int ConnectError { get; set; } = H1InlineNative.EinProgress;

        internal int SocketErrorValue { get; set; }

        public int CreateSocket()
        {
            Calls.Add("createSocket");
            if (IncrementNextSocket)
                return NextSocket++;
            return NextSocket;
        }

        public bool SetNonBlocking(int descriptor)
        {
            Calls.Add("setNonBlocking:" + descriptor);
            return true;
        }

        public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error)
        {
            Calls.Add("connect:" + descriptor);
            error = ConnectError;
            return ConnectResult;
        }

        public bool ArmWrite(int descriptor)
        {
            Calls.Add("armWrite:" + descriptor);
            return true;
        }

        public bool TryGetSocketError(int descriptor, out int error)
        {
            Calls.Add("getSocketError:" + descriptor);
            error = SocketErrorValue;
            return true;
        }

        public void Close(int descriptor)
        {
            Calls.Add("close:" + descriptor);
            Closed.Add(descriptor);
        }
    }

    private sealed class FakeDownstreamLeg : IH2H1InlineDownstreamLeg
    {
        private readonly Queue<byte> readable = new();
        private readonly List<byte> outbound = new();
        private readonly List<int> writeSpans = new();

        internal bool WriteWouldBlock { get; set; }

        internal bool Closed { get; set; }

        internal int ReadCalls { get; private set; }

        internal byte[] Outbound => outbound.ToArray();

        internal List<int> WriteSpans => writeSpans;

        internal void Queue(byte[] plaintext)
        {
            foreach (var value in plaintext)
                readable.Enqueue(value);
        }

        internal void QueueWindowUpdate(int streamId, int increment)
        {
            var payload = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)increment);
            Queue(Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, streamId, payload));
        }

        public H2H1InlineIoStatus ReadPlaintext(Span<byte> destination, out int read)
        {
            ReadCalls++;
            if (Closed)
            {
                read = 0;
                return H2H1InlineIoStatus.Closed;
            }

            if (readable.Count == 0)
            {
                read = 0;
                return H2H1InlineIoStatus.WouldBlock;
            }

            var count = Math.Min(destination.Length, readable.Count);
            for (var i = 0; i < count; i++)
                destination[i] = readable.Dequeue();
            read = count;
            return H2H1InlineIoStatus.Progress;
        }

        public H2H1InlineIoStatus WritePlaintext(ReadOnlySpan<byte> source, out int written)
        {
            if (WriteWouldBlock)
            {
                written = 0;
                return H2H1InlineIoStatus.WouldBlock;
            }

            writeSpans.Add(source.Length);
            for (var i = 0; i < source.Length; i++)
                outbound.Add(source[i]);
            written = source.Length;
            return H2H1InlineIoStatus.Progress;
        }
    }

    private sealed class FakeOriginLeg : IH2H1InlineOriginLeg
    {
        private readonly Queue<byte> readable = new();
        private readonly List<byte> written = new();

        internal bool WriteWouldBlock { get; set; }

        internal bool ReadWouldBlock { get; set; }

        internal int WriteCalls { get; private set; }

        internal int ReadCalls { get; private set; }

        internal int CloseCalls { get; private set; }

        internal bool WasClosed => CloseCalls > 0;

        internal byte[] Written => written.ToArray();

        internal string WrittenText => Encoding.ASCII.GetString(Written);

        internal void QueueResponse(string text)
        {
            foreach (var value in Encoding.ASCII.GetBytes(text))
                readable.Enqueue(value);
        }

        public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int written)
        {
            WriteCalls++;
            if (WriteWouldBlock)
            {
                written = 0;
                return H2H1InlineIoStatus.WouldBlock;
            }

            for (var i = 0; i < source.Length; i++)
                this.written.Add(source[i]);
            written = source.Length;
            return H2H1InlineIoStatus.Progress;
        }

        public H2H1InlineIoStatus Read(Span<byte> destination, out int read)
        {
            ReadCalls++;
            if (ReadWouldBlock || readable.Count == 0)
            {
                read = 0;
                return H2H1InlineIoStatus.WouldBlock;
            }

            var count = Math.Min(destination.Length, readable.Count);
            for (var i = 0; i < count; i++)
                destination[i] = readable.Dequeue();
            read = count;
            return H2H1InlineIoStatus.Progress;
        }

        public void Close() => CloseCalls++;
    }

    private sealed class RecordingHeaderListener : IHeaderListener
    {
        internal List<(string Name, string Value)> Headers { get; } = new();

        public bool RetainsHeaderBuffers => false;

        public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
            Headers.Add((Encoding.ASCII.GetString(name.Span), Encoding.ASCII.GetString(value.Span)));
    }

    private static byte[] Frame(Http2FrameType type, Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];
        Http2FrameHeader.Write(frame, payload.Length, type, flags, streamId);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static byte[] Encode(params (string Name, string Value)[] headers)
    {
        var encoder = new HpackEncoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var header in headers)
        {
            encoder.EncodeHeader(
                writer,
                Encoding.ASCII.GetBytes(header.Name),
                Encoding.ASCII.GetBytes(header.Value),
                false,
                HpackUtil.IndexType.None,
                true);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] ClientGet(
        string path = "/",
        string authority = "origin.test",
        int? initialWindowSize = null,
        string method = "GET")
    {
        var bytes = new List<byte>();
        bytes.AddRange(H2H1InlineConnectionState.ClientPreface);

        if (initialWindowSize.HasValue)
        {
            var settings = new byte[6];
            BinaryPrimitives.WriteUInt16BigEndian(settings, (ushort)Http2SettingsId.InitialWindowSize);
            BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(2), (uint)initialWindowSize.Value);
            bytes.AddRange(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, settings));
        }
        else
        {
            bytes.AddRange(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, ReadOnlySpan<byte>.Empty));
        }

        var headers = Encode(
            (":method", method),
            (":scheme", "https"),
            (":path", path),
            (":authority", authority));
        bytes.AddRange(Frame(
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            1,
            headers));
        return bytes.ToArray();
    }

    private static byte[] RequestFrame(
        int streamId,
        string path = "/",
        string authority = "origin.test",
        string method = "GET")
    {
        var headers = Encode(
            (":method", method),
            (":scheme", "https"),
            (":path", path),
            (":authority", authority));
        return Frame(
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            streamId,
            headers);
    }

    private static byte[] ClientFrames(int? initialWindowSize, params (int StreamId, string Path)[] requests)
    {
        var bytes = new List<byte>();
        bytes.AddRange(H2H1InlineConnectionState.ClientPreface);

        if (initialWindowSize.HasValue)
        {
            var settings = new byte[6];
            BinaryPrimitives.WriteUInt16BigEndian(settings, (ushort)Http2SettingsId.InitialWindowSize);
            BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(2), (uint)initialWindowSize.Value);
            bytes.AddRange(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, settings));
        }
        else
        {
            bytes.AddRange(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, ReadOnlySpan<byte>.Empty));
        }

        foreach (var request in requests)
        {
            var headers = Encode(
                (":method", "GET"),
                (":scheme", "https"),
                (":path", request.Path),
                (":authority", "origin.test"));
            bytes.AddRange(Frame(
                Http2FrameType.Headers,
                Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
                request.StreamId,
                headers));
        }

        return bytes.ToArray();
    }

    private static List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)> ParseFrames(byte[] wire)
    {
        var frames = new List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)>();
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var length = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            Assert.IsTrue(offset + 9 + length <= wire.Length, "Outbound wire must contain only complete frames.");
            var type = (Http2FrameType)wire[offset + 3];
            var flags = (Http2FrameFlag)wire[offset + 4];
            var streamId = ((wire[offset + 5] & 0x7f) << 24)
                | (wire[offset + 6] << 16)
                | (wire[offset + 7] << 8)
                | wire[offset + 8];
            var payload = wire[(offset + 9)..(offset + 9 + length)];
            frames.Add((type, flags, streamId, payload));
            offset += 9 + length;
        }

        Assert.AreEqual(wire.Length, offset, "Outbound wire must not end with a partial frame.");
        return frames;
    }

    private static List<(string Name, string Value)> DecodeHeaders(byte[] block)
    {
        var decoder = new HpackDecoder(H2H1InlineConnectionState.BufferBytes, 4096);
        var listener = new RecordingHeaderListener();
        decoder.Decode(block, listener);
        Assert.IsFalse(decoder.EndHeaderBlock(), "A response HPACK block must end cleanly.");
        return listener.Headers;
    }

    [TestMethod]
    public void BodylessGet_WritesOriginRequestAndFramesContentLengthResponseBack()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet("/hello", "origin.test"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);
        Assert.AreEqual(1, loop.ActiveStreamId);
        Assert.IsTrue(
            origin.WrittenText.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal),
            "The origin must receive the request line. Got: " + origin.WrittenText);
        StringAssert.Contains(origin.WrittenText, "Host: origin.test\r\n");
        Assert.IsTrue(
            origin.WrittenText.EndsWith("\r\n\r\n", StringComparison.Ordinal),
            "A bodyless GET must end with the request head terminator.");

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.AreEqual(H2H1InlineInterest.DownstreamRead, loop.Interest);

        var frames = ParseFrames(downstream.Outbound);
        var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).ToList();
        Assert.AreEqual(1, headers.Count, "The response head must be framed as one HEADERS frame.");
        Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndHeaders) != 0);
        Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndStream) == 0);

        var decoded = DecodeHeaders(headers[0].Payload);
        Assert.IsTrue(decoded.Contains((":status", "200")), "Decoded HEADERS must carry :status 200.");
        Assert.IsTrue(decoded.Contains(("content-length", "5")), "Decoded HEADERS must carry content-length 5.");

        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(data[0].Payload));
        Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0, "The final DATA frame must end the stream.");
    }

    [TestMethod]
    public void OriginWriteWouldBlock_PausesOnOriginWriteAndResumesWhenWritable()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg { WriteWouldBlock = true };
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.Open, loop.State, loop.FailureReason);
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginWrite) != 0,
            "An origin write EAGAIN must arm OriginWrite interest.");
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginRead) == 0,
            "Origin response reads must wait until the staged request is fully written.");
        Assert.AreEqual(0, origin.Written.Length, "A blocked origin write must not deliver request bytes.");

        origin.WriteWouldBlock = false;
        loop.OnOriginWritable();

        Assert.IsTrue(
            origin.WrittenText.StartsWith("GET / HTTP/1.1\r\n", StringComparison.Ordinal),
            "The staged request must be delivered once the origin is writable.");
        Assert.IsTrue((loop.Interest & H2H1InlineInterest.OriginWrite) == 0);
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginRead) != 0,
            "Once the request is written the loop must arm OriginRead interest.");
    }

    [TestMethod]
    public void OriginReadWouldBlock_ArmsOriginReadAndResumesWhenResponseArrives()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginRead) != 0,
            "An origin read EAGAIN must arm OriginRead interest.");
        var readsAfterFirstBlock = origin.ReadCalls;

        loop.OnOriginReadable();
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State);
        Assert.IsTrue((loop.Interest & H2H1InlineInterest.OriginRead) != 0);
        Assert.AreEqual(readsAfterFirstBlock + 1, origin.ReadCalls, "The readable event must retry the origin read.");

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var data = ParseFrames(downstream.Outbound)
            .Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1)
            .ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(data[0].Payload));
        Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0);
    }

    [TestMethod]
    public void SendWindowZero_PausesOriginReadUntilWindowUpdate()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet(initialWindowSize: 0));
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);
        Assert.AreEqual(0, loop.Flow.StreamWindow(1), "The client SETTINGS must drive the stream send window to zero.");

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.FlowBlocked, loop.State, loop.FailureReason);
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginRead) == 0,
            "A flow-blocked stream must pause origin read interest.");
        var readsWhileBlocked = origin.ReadCalls;
        var blockedFrames = ParseFrames(downstream.Outbound);
        Assert.AreEqual(1, blockedFrames.Count(f => f.Type == Http2FrameType.Headers && f.StreamId == 1));
        Assert.AreEqual(0, blockedFrames.Count(f => f.Type == Http2FrameType.Data && f.StreamId == 1),
            "No DATA may be emitted while the send window is zero.");

        downstream.QueueWindowUpdate(1, 65535);
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.ResponseBody, loop.State, loop.FailureReason);
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginRead) != 0,
            "WINDOW_UPDATE must resume origin read interest for the blocked stream.");
        Assert.AreEqual(readsWhileBlocked + 1, origin.ReadCalls,
            "The loop must read the origin body only after credit is granted.");

        origin.QueueResponse("body");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var data = ParseFrames(downstream.Outbound)
            .Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1)
            .ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("body", Encoding.ASCII.GetString(data[0].Payload));
        Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0);
    }

    [TestMethod]
    public void ResponseLargerThan64KiB_StreamsInMultipleDataFrames()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet(initialWindowSize: 200_000));
        downstream.QueueWindowUpdate(0, 200_000);
        loop.OnDownstreamReadable();
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        const int bodyLength = 70_000;
        var body = new string('a', bodyLength);
        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: " + bodyLength + "\r\n\r\n" + body);
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.IsTrue(data.Count > 1, "A body larger than 64 KiB must stream across multiple DATA frames.");
        var total = 0;
        for (var i = 0; i < data.Count; i++)
        {
            Assert.IsTrue(data[i].Payload.Length <= Http2WireBufferPool.MaxDataPayloadBytes);
            total += data[i].Payload.Length;
            var isLast = i == data.Count - 1;
            Assert.AreEqual(
                isLast,
                (data[i].Flags & Http2FrameFlag.EndStream) != 0,
                "Only the final DATA frame must carry END_STREAM.");
        }

        Assert.AreEqual(bodyLength, total);
        Assert.AreEqual(body, Encoding.ASCII.GetString(data.SelectMany(f => f.Payload).ToArray()));
    }

    [TestMethod]
    public void LargeDataFrames_AreRecordAlignedAndFlushCoalescedPerDrain()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet(initialWindowSize: 200_000));
        downstream.QueueWindowUpdate(0, 200_000);
        loop.OnDownstreamReadable();
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        const int bodyLength = 50_000;
        var body = new string('a', bodyLength);
        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: " + bodyLength + "\r\n\r\n" + body);
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.IsTrue(data.Count > 1, "The body must stream across multiple DATA frames.");
        for (var i = 0; i < data.Count; i++)
        {
            Assert.IsTrue(
                data[i].Payload.Length <= 16384 - Http2WireBufferPool.FrameHeaderBytes,
                "Inline DATA payloads must leave room for the 9-byte frame header inside one 16384-byte TLS record; got "
                + data[i].Payload.Length + ".");
            Assert.IsTrue(
                Http2WireBufferPool.FrameHeaderBytes + data[i].Payload.Length <= 16384,
                "A full DATA frame must fit one TLS plaintext record without a split header record.");
        }

        Assert.IsTrue(
            downstream.WriteSpans.Any(length => length > Http2WireBufferPool.FullFrameBufferSize),
            "Consecutive DATA frames in one drain must be flushed together instead of flushing each frame. Spans: "
            + string.Join(",", downstream.WriteSpans));
        Assert.AreEqual(bodyLength, data.Sum(f => f.Payload.Length));
        Assert.AreEqual(body, Encoding.ASCII.GetString(data.SelectMany(f => f.Payload).ToArray()));
    }

    [TestMethod]
    public void HeadResponse_FramesHeadersWithEndStreamAndEmitsNoData()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet(method: "HEAD"));
        loop.OnDownstreamReadable();
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\n");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).ToList();
        Assert.AreEqual(1, headers.Count);
        Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndHeaders) != 0);
        Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndStream) != 0);
        Assert.AreEqual(0, frames.Count(f => f.Type == Http2FrameType.Data && f.StreamId == 1));
    }

    [TestMethod]
    public void NoContentAndNotModifiedResponses_EmitHeadersEndStreamAndNoData()
    {
        foreach (var statusLine in new[] { "HTTP/1.1 204 No Content\r\n", "HTTP/1.1 304 Not Modified\r\n" })
        {
            var downstream = new FakeDownstreamLeg();
            var origin = new FakeOriginLeg();
            using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

            downstream.Queue(ClientGet());
            loop.OnDownstreamReadable();
            Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

            origin.QueueResponse(statusLine + "Content-Length: 5\r\n\r\n");
            loop.OnOriginReadable();

            Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, statusLine + loop.FailureReason);
            var frames = ParseFrames(downstream.Outbound);
            var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).ToList();
            Assert.AreEqual(1, headers.Count);
            Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndHeaders) != 0);
            Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndStream) != 0);
            Assert.AreEqual(0, frames.Count(f => f.Type == Http2FrameType.Data && f.StreamId == 1));
        }
    }

    [TestMethod]
    public void InterimResponse_FramesInterimHeadersThenFinalResponse()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        origin.QueueResponse(
            "HTTP/1.1 103 Early Hints\r\nLink: </style.css>; rel=preload\r\n\r\n"
            + "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).ToList();
        Assert.AreEqual(2, headers.Count, "An interim response must frame its own HEADERS before the final head.");
        Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndHeaders) != 0);
        Assert.IsTrue((headers[0].Flags & Http2FrameFlag.EndStream) == 0);
        var interim = DecodeHeaders(headers[0].Payload);
        Assert.IsTrue(interim.Contains((":status", "103")));
        Assert.IsTrue((headers[1].Flags & Http2FrameFlag.EndHeaders) != 0);
        Assert.IsTrue((headers[1].Flags & Http2FrameFlag.EndStream) == 0);
        var final = DecodeHeaders(headers[1].Payload);
        Assert.IsTrue(final.Contains((":status", "200")));
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(data[0].Payload));
        Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0);
    }

    [TestMethod]
    public void ChunkedResponseWithTrailers_DechunksAndFramesTrailingHeaders()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        origin.QueueResponse(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"
            + "5\r\nhello\r\n"
            + "6\r\n world\r\n"
            + "0\r\n"
            + "X-Checksum: abc\r\n"
            + "X-Extra: def\r\n\r\n");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.IsTrue(data.Count > 1, "Each origin chunk must be emitted as DATA without chunk framing.");
        Assert.AreEqual("hello world", Encoding.ASCII.GetString(data.SelectMany(f => f.Payload).ToArray()));
        Assert.IsTrue(data.All(f => (f.Flags & Http2FrameFlag.EndStream) == 0),
            "Trailing HEADERS carry END_STREAM when trailers are present.");

        var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).ToList();
        Assert.AreEqual(2, headers.Count, "The trailer block must be framed as trailing HEADERS.");
        var trailers = headers[1];
        Assert.IsTrue((trailers.Flags & Http2FrameFlag.EndHeaders) != 0);
        Assert.IsTrue((trailers.Flags & Http2FrameFlag.EndStream) != 0);
        var decoded = DecodeHeaders(trailers.Payload);
        Assert.IsTrue(decoded.Contains(("x-checksum", "abc")));
        Assert.IsTrue(decoded.Contains(("x-extra", "def")));
    }

    [TestMethod]
    public void RequestStartsOriginDial_AndHoldsRequestUntilDialCompletes()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        var ops = new FakeDialOps { NextSocket = 41 };
        var descriptors = new List<int>();
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            descriptor =>
            {
                descriptors.Add(descriptor);
                return origin;
            },
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientGet("/dial", "origin.test"));
        loop.OnDownstreamReadable();

        CollectionAssert.AreEqual(
            new[] { "createSocket", "setNonBlocking:41", "connect:41", "armWrite:41" },
            ops.Calls);
        Assert.IsNotNull(loop.OriginDial, "The request must start a non-blocking origin dial.");
        Assert.AreEqual(1, loop.ActiveStreamId);
        Assert.AreEqual(H2H1InlineLoopState.Open, loop.State, loop.FailureReason);
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginWrite) != 0,
            "An in-flight origin dial must arm OriginWrite interest.");
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.OriginRead) == 0,
            "Origin reads must wait for the dial to complete.");
        Assert.AreEqual(0, descriptors.Count, "The origin leg must not be built before the dial connects.");
        Assert.AreEqual(0, origin.WriteCalls, "The request must not be written while the dial is in flight.");
        Assert.AreEqual(0, origin.Written.Length);

        loop.OnOriginWritable();

        CollectionAssert.AreEqual(new[] { 41 }, descriptors);
        Assert.IsNull(loop.OriginDial);
        Assert.IsTrue(
            origin.WrittenText.StartsWith("GET /dial HTTP/1.1\r\n", StringComparison.Ordinal),
            "The staged request must be written once the dial connects. Got: " + origin.WrittenText);
        StringAssert.Contains(origin.WrittenText, "Host: origin.test\r\n");
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);
        Assert.IsTrue((loop.Interest & H2H1InlineInterest.OriginWrite) == 0);
        Assert.IsTrue((loop.Interest & H2H1InlineInterest.OriginRead) != 0);
    }

    [TestMethod]
    public void DialImmediateConnect_ThenExistingGetResponsePathCompletes()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        var ops = new FakeDialOps { NextSocket = 42, ConnectResult = 0 };
        var descriptors = new List<int>();
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            descriptor =>
            {
                descriptors.Add(descriptor);
                return origin;
            },
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientGet("/hello", "origin.test"));
        loop.OnDownstreamReadable();

        CollectionAssert.AreEqual(new[] { "createSocket", "setNonBlocking:42", "connect:42" }, ops.Calls);
        CollectionAssert.AreEqual(new[] { 42 }, descriptors);
        Assert.IsNull(loop.OriginDial);
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);
        Assert.IsTrue(
            origin.WrittenText.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal),
            "An immediate connect must write the request without a dial event.");

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).ToList();
        Assert.AreEqual(1, headers.Count);
        var decoded = DecodeHeaders(headers[0].Payload);
        Assert.IsTrue(decoded.Contains((":status", "200")));
        Assert.IsTrue(decoded.Contains(("content-length", "5")));
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("hello", Encoding.ASCII.GetString(data[0].Payload));
        Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0);
    }

    [TestMethod]
    public void SynchronousDialFailure_FailsLoopWithoutWritingRequestOrResponse()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        var ops = new FakeDialOps { NextSocket = 43, ConnectResult = -1, ConnectError = 111 };
        var factoryCalled = false;
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            _ =>
            {
                factoryCalled = true;
                return origin;
            },
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
        StringAssert.Contains(loop.FailureReason ?? string.Empty, "dial");
        StringAssert.Contains(loop.FailureReason ?? string.Empty, "ConnectFailed");
        CollectionAssert.AreEqual(new[] { 43 }, ops.Closed);
        Assert.IsFalse(factoryCalled);
        Assert.IsNull(loop.OriginDial);
        Assert.AreEqual(0, origin.WriteCalls, "A failed dial must not write the request.");
        Assert.AreEqual(H2H1InlineInterest.None, loop.Interest);
        var frames = ParseFrames(downstream.Outbound);
        Assert.AreEqual(
            0,
            frames.Count(f => f.StreamId == 1
                && (f.Type == Http2FrameType.Headers || f.Type == Http2FrameType.Data)));
    }

    [TestMethod]
    public void SocketErrorDialFailure_FailsLoopWithoutWritingResponse()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        var ops = new FakeDialOps { NextSocket = 44, SocketErrorValue = 111 };
        var descriptors = new List<int>();
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            descriptor =>
            {
                descriptors.Add(descriptor);
                return origin;
            },
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();
        Assert.IsNotNull(loop.OriginDial);
        Assert.AreEqual(H2H1InlineLoopState.Open, loop.State, loop.FailureReason);

        loop.OnOriginWritable();

        Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
        StringAssert.Contains(loop.FailureReason ?? string.Empty, "dial");
        StringAssert.Contains(loop.FailureReason ?? string.Empty, "SocketError");
        CollectionAssert.AreEqual(new[] { 44 }, ops.Closed);
        Assert.AreEqual(0, descriptors.Count);
        Assert.AreEqual(0, origin.WriteCalls, "A failed dial must not write the request.");
        Assert.AreEqual(H2H1InlineInterest.None, loop.Interest);
        var frames = ParseFrames(downstream.Outbound);
        Assert.AreEqual(
            0,
            frames.Count(f => f.StreamId == 1
                && (f.Type == Http2FrameType.Headers || f.Type == Http2FrameType.Data)));
    }

    [TestMethod]
    public void FailedDial_LeavesSiblingLoopExchangeUnaffected()
    {
        var failedDownstream = new FakeDownstreamLeg();
        var failedOrigin = new FakeOriginLeg();
        var failedOps = new FakeDialOps { NextSocket = 45, SocketErrorValue = 111 };
        using var failed = new H2H1InlineLoop(
            failedDownstream,
            failedOps,
            OriginAddress,
            _ => failedOrigin,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        var healthyDownstream = new FakeDownstreamLeg();
        var healthyOrigin = new FakeOriginLeg();
        var healthyOps = new FakeDialOps { NextSocket = 46, SocketErrorValue = 0 };
        var healthyDescriptors = new List<int>();
        using var healthy = new H2H1InlineLoop(
            healthyDownstream,
            healthyOps,
            OriginAddress,
            descriptor =>
            {
                healthyDescriptors.Add(descriptor);
                return healthyOrigin;
            },
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        failedDownstream.Queue(ClientGet());
        failed.OnDownstreamReadable();
        healthyDownstream.Queue(ClientGet("/ok", "origin.test"));
        healthy.OnDownstreamReadable();

        failed.OnOriginWritable();
        Assert.AreEqual(H2H1InlineLoopState.Failed, failed.State);

        healthy.OnOriginWritable();
        healthyOrigin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        healthy.OnOriginReadable();

        CollectionAssert.AreEqual(new[] { 46 }, healthyDescriptors);
        Assert.AreEqual(H2H1InlineLoopState.Completed, healthy.State, healthy.FailureReason);
        var data = ParseFrames(healthyDownstream.Outbound)
            .Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1)
            .ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(data[0].Payload));
    }

    [TestMethod]
    public void OriginDialDeadlineExpiry_FailsLoop()
    {
        var downstream = new FakeDownstreamLeg();
        var origin = new FakeOriginLeg();
        var ops = new FakeDialOps { NextSocket = 47 };
        var descriptors = new List<int>();
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            descriptor =>
            {
                descriptors.Add(descriptor);
                return origin;
            },
            connectTimeoutMilliseconds: 200,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();
        Assert.IsNotNull(loop.OriginDial);
        Assert.AreEqual(1_200L, loop.OriginDial.DeadlineMilliseconds);
        Assert.IsFalse(loop.CheckOriginDialDeadline(1_199));
        Assert.AreEqual(H2H1InlineLoopState.Open, loop.State, loop.FailureReason);
        Assert.AreEqual(0, ops.Closed.Count);

        Assert.IsTrue(loop.CheckOriginDialDeadline(1_200));

        Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
        StringAssert.Contains(loop.FailureReason ?? string.Empty, "dial");
        StringAssert.Contains(loop.FailureReason ?? string.Empty, "TimedOut");
        CollectionAssert.AreEqual(new[] { 47 }, ops.Closed);
        Assert.IsNull(loop.OriginDial);
        Assert.AreEqual(0, descriptors.Count);
        Assert.AreEqual(0, origin.WriteCalls, "An expired dial must not write the request.");
        Assert.AreEqual(H2H1InlineInterest.None, loop.Interest);
        var frames = ParseFrames(downstream.Outbound);
        Assert.AreEqual(
            0,
            frames.Count(f => f.StreamId == 1
                && (f.Type == Http2FrameType.Headers || f.Type == Http2FrameType.Data)));
    }

    private sealed class MultiOriginFactory
    {
        internal List<(int Descriptor, FakeOriginLeg Leg)> Origins { get; } = new();

        internal FakeOriginLeg Create(int descriptor)
        {
            var leg = new FakeOriginLeg();
            Origins.Add((descriptor, leg));
            return leg;
        }
    }

    [TestMethod]
    public void TwoConcurrentGetsOnOneConnection_BothComplete()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 60, IncrementNextSocket = true, ConnectResult = 0 };
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientFrames(null, (1, "/one"), (3, "/two")));
        loop.OnDownstreamReadable();

        Assert.AreEqual(2, factory.Origins.Count, "Each concurrent stream must dial its own origin.");
        Assert.AreNotEqual(factory.Origins[0].Descriptor, factory.Origins[1].Descriptor);
        var originOne = factory.Origins[0].Leg;
        var originTwo = factory.Origins[1].Leg;
        StringAssert.Contains(originOne.WrittenText, "GET /one HTTP/1.1\r\n");
        StringAssert.Contains(originTwo.WrittenText, "GET /two HTTP/1.1\r\n");

        originOne.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none");
        originTwo.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\ntwo");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        foreach (var (streamId, expectedLabel, expectedBody) in new[] { (1, ":status", "one"), (3, ":status", "two") })
        {
            var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == streamId).ToList();
            Assert.AreEqual(1, headers.Count, "Stream " + streamId + " must receive one response HEADERS frame.");
            var decoded = DecodeHeaders(headers[0].Payload);
            Assert.IsTrue(decoded.Contains((expectedLabel, "200")));
            var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == streamId).ToList();
            Assert.AreEqual(1, data.Count, "Stream " + streamId + " must receive one DATA frame.");
            Assert.AreEqual(expectedBody, Encoding.ASCII.GetString(data[0].Payload));
            Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0);
        }
    }

    [TestMethod]
    public void FlowBlockedStream_DoesNotStarveSiblingOriginRead()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 70, IncrementNextSocket = true, ConnectResult = 0 };
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientFrames(initialWindowSize: 10, (1, "/blocked"), (3, "/sibling")));
        loop.OnDownstreamReadable();
        Assert.AreEqual(2, factory.Origins.Count);

        factory.Origins[0].Leg.QueueResponse(
            "HTTP/1.1 200 OK\r\nContent-Length: 20\r\n\r\n" + new string('a', 20));
        factory.Origins[1].Leg.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello");
        loop.OnOriginReadable();

        var blockedFrames = ParseFrames(downstream.Outbound);
        var siblingHeaders = blockedFrames
            .Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 3)
            .ToList();
        Assert.AreEqual(1, siblingHeaders.Count, "The unblocked sibling must frame its response head.");
        var siblingData = blockedFrames
            .Where(f => f.Type == Http2FrameType.Data && f.StreamId == 3)
            .ToList();
        Assert.AreEqual(1, siblingData.Count, "The unblocked sibling must complete while the sibling is flow-blocked.");
        Assert.AreEqual("hello", Encoding.ASCII.GetString(siblingData[0].Payload));
        Assert.IsTrue((siblingData[0].Flags & Http2FrameFlag.EndStream) != 0);

        var blockedData = blockedFrames
            .Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1)
            .SelectMany(f => f.Payload)
            .ToArray();
        Assert.AreEqual(10, blockedData.Length, "The flow-blocked stream must emit only its granted credit.");
        Assert.IsTrue((loop.Interest & H2H1InlineInterest.OriginRead) == 0,
            "A flow-blocked stream must not keep origin read interest armed.");

        downstream.QueueWindowUpdate(1, 10);
        loop.OnDownstreamReadable();
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var finalStreamOne = ParseFrames(downstream.Outbound)
            .Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1)
            .ToList();
        Assert.AreEqual(new string('a', 20), Encoding.ASCII.GetString(finalStreamOne.SelectMany(f => f.Payload).ToArray()));
        Assert.IsTrue((finalStreamOne[^1].Flags & Http2FrameFlag.EndStream) != 0);
    }

    [TestMethod]
    public void RstStreamOnOneStream_LeavesSiblingExchangeIntact()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 80, IncrementNextSocket = true, ConnectResult = 0 };
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientFrames(null, (1, "/reset"), (3, "/keep")));
        loop.OnDownstreamReadable();
        Assert.AreEqual(2, factory.Origins.Count);

        var resetPayload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(resetPayload, (uint)Http2ErrorCode.Cancel);
        downstream.Queue(Frame(Http2FrameType.RstStream, (Http2FrameFlag)0, 1, resetPayload));
        loop.OnDownstreamReadable();

        Assert.IsTrue(factory.Origins[0].Leg.WasClosed, "RST_STREAM must close that stream's origin.");
        Assert.IsFalse(factory.Origins[1].Leg.WasClosed, "RST_STREAM must not close the sibling's origin.");

        factory.Origins[1].Leg.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nkeep");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(downstream.Outbound);
        Assert.AreEqual(0, frames.Count(f => f.StreamId == 1
            && (f.Type == Http2FrameType.Headers || f.Type == Http2FrameType.Data)),
            "The reset stream must not receive response frames.");
        var headers = frames.Where(f => f.Type == Http2FrameType.Headers && f.StreamId == 3).ToList();
        Assert.AreEqual(1, headers.Count);
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 3).ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("keep", Encoding.ASCII.GetString(data[0].Payload));
        Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0);
    }

    [TestMethod]
    public void ThirdStreamOverConcurrentCap_IsRefusedWithRefusedStream()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 90, IncrementNextSocket = true, ConnectResult = 0 };
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 2);

        downstream.Queue(ClientFrames(null, (1, "/a"), (3, "/b"), (5, "/c")));
        loop.OnDownstreamReadable();

        Assert.AreEqual(2, factory.Origins.Count, "Only the streams within the cap may open origins.");
        var frames = ParseFrames(downstream.Outbound);
        var rst = frames.Where(f => f.Type == Http2FrameType.RstStream && f.StreamId == 5).ToList();
        Assert.AreEqual(1, rst.Count, "The over-cap stream must be refused with RST_STREAM.");
        Assert.AreEqual((uint)Http2ErrorCode.RefusedStream, BinaryPrimitives.ReadUInt32BigEndian(rst[0].Payload));
        Assert.AreEqual(0, frames.Count(f => f.StreamId == 5
            && (f.Type == Http2FrameType.Headers || f.Type == Http2FrameType.Data)));

        factory.Origins[0].Leg.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\na");
        factory.Origins[1].Leg.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nb");
        loop.OnOriginReadable();
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
    }

    [TestMethod]
    public void ConnectStream_IsRefusedWithRefusedStream()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 100, IncrementNextSocket = true, ConnectResult = 0 };
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8);

        downstream.Queue(ClientGet(method: "CONNECT"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(0, factory.Origins.Count, "CONNECT must not open an origin.");
        var frames = ParseFrames(downstream.Outbound);
        var rst = frames.Where(f => f.Type == Http2FrameType.RstStream && f.StreamId == 1).ToList();
        Assert.AreEqual(1, rst.Count, "CONNECT must produce RST_STREAM(REFUSED_STREAM).");
        Assert.AreEqual((uint)Http2ErrorCode.RefusedStream, BinaryPrimitives.ReadUInt32BigEndian(rst[0].Payload));
    }

    [TestMethod]
    public void SequentialKeepAliveGets_ReusePooledOriginAndDoNotDialTwice()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 110, IncrementNextSocket = true, ConnectResult = 0 };
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8,
            originPool: pool);

        downstream.Queue(ClientGet("/one", "origin.test"));
        loop.OnDownstreamReadable();
        Assert.AreEqual(1, factory.Origins.Count, loop.FailureReason);
        Assert.AreEqual(1, ops.Calls.Count(c => c == "createSocket"));
        var first = factory.Origins[0].Leg;
        first.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.AreEqual(1, pool.Count, "A keep-alive origin must be returned to the shard-local pool.");
        Assert.IsFalse(first.WasClosed, "A pooled origin must stay open.");

        downstream.Queue(RequestFrame(3, "/two"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(1, ops.Calls.Count(c => c == "createSocket"),
            "The later stream must reuse the idle pooled origin instead of dialing twice.");
        Assert.AreEqual(2, factory.Origins.Count,
            "The pooled descriptor must be wrapped in an origin leg for the new stream.");
        Assert.AreEqual(factory.Origins[0].Descriptor, factory.Origins[1].Descriptor,
            "The reused origin leg must wrap the same pooled descriptor.");
        var second = factory.Origins[1].Leg;
        StringAssert.Contains(second.WrittenText, "GET /two HTTP/1.1\r\n");

        second.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\ntwo");
        loop.OnOriginReadable();
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.AreEqual(1, ops.Calls.Count(c => c == "createSocket"));
    }

    [TestMethod]
    public void ConnectionClose_ClosesOriginAndNextGetDialsAgain()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 120, IncrementNextSocket = true, ConnectResult = 0 };
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8,
            originPool: pool);

        downstream.Queue(ClientGet("/close", "origin.test"));
        loop.OnDownstreamReadable();
        var first = factory.Origins[0].Leg;
        first.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.IsTrue(first.WasClosed, "Connection: close must close the origin.");
        Assert.AreEqual(0, pool.Count, "Connection: close must not pool the origin.");

        downstream.Queue(RequestFrame(3, "/next"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(2, ops.Calls.Count(c => c == "createSocket"),
            "After Connection: close the next GET must dial a fresh origin.");
        Assert.AreEqual(2, factory.Origins.Count);
        Assert.AreNotEqual(factory.Origins[0].Descriptor, factory.Origins[1].Descriptor);
    }

    [TestMethod]
    public void OriginCeiling_QueuesSecondStreamAndDirectHandsBackFirstOrigin()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 160, IncrementNextSocket = true, ConnectResult = 0 };
        using var pool = new H2H1InlineOriginPool(capacity: 2, maxPerShard: 2, originCeiling: 1);
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8,
            originPool: pool);

        downstream.Queue(ClientFrames(null, (1, "/a"), (3, "/b")));
        loop.OnDownstreamReadable();

        Assert.AreEqual(1, factory.Origins.Count, "The origin ceiling must allow only one live origin.");
        Assert.AreEqual(1, ops.Calls.Count(c => c == "createSocket"));
        Assert.AreEqual(1, pool.WaiterCount, "The second stream must wait for a direct handoff.");
        var first = factory.Origins[0].Leg;
        StringAssert.Contains(first.WrittenText, "GET /a HTTP/1.1\r\n");
        first.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\na");
        loop.OnOriginReadable();

        Assert.AreEqual(0, pool.WaiterCount);
        Assert.AreEqual(1, pool.LiveCount);
        Assert.AreEqual(0, pool.Count, "A direct handoff must not park the returning origin as idle.");
        Assert.AreEqual(2, factory.Origins.Count, "The waiting stream must reuse the handed-off descriptor.");
        Assert.AreEqual(factory.Origins[0].Descriptor, factory.Origins[1].Descriptor);

        loop.OnOriginWritable();
        var second = factory.Origins[1].Leg;
        StringAssert.Contains(second.WrittenText, "GET /b HTTP/1.1\r\n");
        second.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nb");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.AreEqual(1, ops.Calls.Count(c => c == "createSocket"),
            "The queued stream must reuse the direct handoff without a new dial.");
    }

    [TestMethod]
    public void ReturningOriginWhenPoolAtCap_ClosesExcessDescriptor()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 130, IncrementNextSocket = true, ConnectResult = 0 };
        using var pool = new H2H1InlineOriginPool(capacity: 1);
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8,
            originPool: pool);

        downstream.Queue(ClientFrames(null, (1, "/a"), (3, "/b")));
        loop.OnDownstreamReadable();
        Assert.AreEqual(2, factory.Origins.Count);
        var first = factory.Origins[0].Leg;
        var second = factory.Origins[1].Leg;
        first.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\na");
        second.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nb");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.AreEqual(1, pool.Count, "The cap must bound idle descriptors.");
        Assert.IsTrue(first.WasClosed ^ second.WasClosed,
            "Returning an origin at cap must close the excess descriptor.");
    }

    [TestMethod]
    public void RstStream_DoesNotReturnDirtyOriginToPool()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 140, IncrementNextSocket = true, ConnectResult = 0 };
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8,
            originPool: pool);

        downstream.Queue(ClientGet("/reset", "origin.test"));
        loop.OnDownstreamReadable();
        Assert.AreEqual(1, factory.Origins.Count);
        var resetOrigin = factory.Origins[0].Leg;
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        var resetPayload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(resetPayload, (uint)Http2ErrorCode.Cancel);
        downstream.Queue(Frame(Http2FrameType.RstStream, (Http2FrameFlag)0, 1, resetPayload));
        loop.OnDownstreamReadable();

        Assert.IsTrue(resetOrigin.WasClosed, "RST_STREAM must close the stream's origin.");
        Assert.AreEqual(0, pool.Count, "RST_STREAM must not return a dirty origin to the pool.");

        downstream.Queue(RequestFrame(3, "/after-reset"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(2, ops.Calls.Count(c => c == "createSocket"),
            "A stream after RST_STREAM must dial a fresh origin.");
        Assert.AreEqual(2, factory.Origins.Count);
    }

    [TestMethod]
    public void GoAway_ClosesOriginInsteadOfPooling()
    {
        var downstream = new FakeDownstreamLeg();
        var factory = new MultiOriginFactory();
        var ops = new FakeDialOps { NextSocket = 150, IncrementNextSocket = true, ConnectResult = 0 };
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        using var loop = new H2H1InlineLoop(
            downstream,
            ops,
            OriginAddress,
            factory.Create,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8,
            originPool: pool);

        downstream.Queue(ClientGet("/drain", "origin.test"));
        loop.OnDownstreamReadable();
        var origin = factory.Origins[0].Leg;
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        var goAway = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(goAway.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(goAway.AsSpan(4, 4), (uint)Http2ErrorCode.NoError);
        downstream.Queue(Frame(Http2FrameType.GoAway, (Http2FrameFlag)0, 0, goAway));
        loop.OnDownstreamReadable();

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.IsTrue(origin.WasClosed,
            "GOAWAY must close the origin instead of pooling a dirty descriptor.");
        Assert.AreEqual(0, pool.Count);
    }
}
