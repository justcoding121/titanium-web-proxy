using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class H3OneThreadH2ConnectionTests
{
    [TestMethod]
    public void Start_EmitsClientPrefaceAndSettings()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.Start();
        var output = connection.TakeOutput();
        var preface = Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");
        CollectionAssert.AreEqual(preface, output.Take(preface.Length).ToArray());
        var settings = output.Skip(preface.Length).ToArray();
        Assert.AreEqual(15, settings.Length);
        Assert.AreEqual((byte)Http2FrameType.Settings, settings[3]);
        Assert.AreEqual(6, (settings[0] << 16) | (settings[1] << 8) | settings[2]);
        Assert.AreEqual(0, settings[8]);
        Assert.AreEqual((byte)2, settings[10]);
        Assert.AreEqual((byte)0, settings[9]);
        Assert.AreEqual(0, (settings[13] << 8) | settings[14]);
        Assert.IsFalse(connection.HasOutput);
    }

    [TestMethod]
    public void OpenStream_EncodesHeadersAndSkipsForbiddenFields()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test:443", "/a",
            new[]
            {
                ("x-test", "yes"),
                ("connection", "keep-alive"),
                ("host", "example.test"),
                ("te", "trailers"),
            },
            sink, out var streamId));
        Assert.AreEqual(1, streamId);
        Assert.AreEqual(1, connection.ActiveStreams);
        var output = connection.TakeOutput();
        Assert.AreEqual((byte)Http2FrameType.Headers, output[3]);
        Assert.AreEqual((byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream), output[4]);
        Assert.AreEqual(1, (output[5] << 24) | (output[6] << 16) | (output[7] << 8) | output[8]);
        var length = (output[0] << 16) | (output[1] << 8) | output[2];

        var listener = new RecordingHeaderListener();
        var decoder = new Decoder(65_536, 4096);
        decoder.Decode(output.AsSpan(9, length), listener);
        var headers = listener.Seen.ToDictionary(h => h.Name, h => h.Value);
        Assert.AreEqual("GET", headers[":method"]);
        Assert.AreEqual("https", headers[":scheme"]);
        Assert.AreEqual("example.test:443", headers[":authority"]);
        Assert.AreEqual("/a", headers[":path"]);
        Assert.AreEqual("yes", headers["x-test"]);
        Assert.IsFalse(headers.ContainsKey("connection"));
        Assert.IsFalse(headers.ContainsKey("host"));
        Assert.IsFalse(headers.ContainsKey("te"));
    }

    [TestMethod]
    public void ManyResponsesOnOneConnection_KeepStatusPastHeaderSizeLimit()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        var block = HpackResponse(200, ("content-length", "0"));
        for (var i = 0; i < 4000; i++)
        {
            Assert.IsTrue(connection.TryOpenStream(
                "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var streamId));
            connection.OnPlaintext(Frame(Http2FrameType.Headers,
                (byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream), streamId, block));
            Assert.AreEqual(i + 1, sink.Headers.Count, "stream " + i + " must deliver headers");
            var (qpack, status, _) = sink.Headers[i];
            Assert.IsTrue(qpack.Length > 0, "stream " + i + " must emit a non-empty QPACK block");
            Assert.AreEqual(200, status, "stream " + i + " must decode :status");
        }
    }

    [TestMethod]
    public void ResponseHeadersAndData_ProducesQpackAndWindowUpdates()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var streamId));
        _ = connection.TakeOutput();

        var block = HpackResponse(200, ("content-length", "2"));
        connection.OnPlaintext(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndHeaders, streamId, block));
        Assert.AreEqual(1, sink.Headers.Count);
        Assert.AreEqual(200, sink.Headers[0].Status);
        Assert.IsFalse(sink.Headers[0].EndStream);
        Assert.IsTrue(sink.Headers[0].Qpack.Length > 0);
        Assert.IsFalse(connection.HasOutput);

        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, streamId, "ok"u8));
        Assert.AreEqual(1, sink.Data.Count);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(sink.Data[0].Data));
        Assert.IsTrue(sink.Data[0].EndStream);
        Assert.AreEqual(0, connection.ActiveStreams);

        var output = connection.TakeOutput();
        var frames = ParseFrames(output);
        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual(Http2FrameType.WindowUpdate, frames[0].Type);
        Assert.AreEqual(0, frames[0].StreamId);
        Assert.AreEqual(2, frames[0].Increment);
        Assert.AreEqual(Http2FrameType.WindowUpdate, frames[1].Type);
        Assert.AreEqual(1, frames[1].StreamId);
        Assert.AreEqual(2, frames[1].Increment);
    }

    [TestMethod]
    public void HeadersSplitAcrossContinuation_AreAssembled()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var streamId));
        _ = connection.TakeOutput();

        var block = HpackResponse(204);
        var split = block.Length / 2;
        connection.OnPlaintext(Frame(Http2FrameType.Headers, (byte)Http2FrameFlag.EndStream, streamId, block.AsSpan(0, split)));
        Assert.AreEqual(0, sink.Headers.Count);
        connection.OnPlaintext(Frame(Http2FrameType.Continuation,
            (byte)Http2FrameFlag.EndHeaders, streamId, block.AsSpan(split)));
        Assert.AreEqual(1, sink.Headers.Count);
        Assert.AreEqual(204, sink.Headers[0].Status);
        Assert.IsTrue(sink.Headers[0].EndStream);
        Assert.AreEqual(0, connection.ActiveStreams);
    }

    [TestMethod]
    public void PaddedHeadersAndPriorityFlags_AreParsed()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var streamId));
        _ = connection.TakeOutput();

        var block = HpackResponse(200);
        var payload = new byte[1 + 5 + block.Length + 3];
        payload[0] = 3;
        payload[6] = 0x20;
        block.CopyTo(payload, 6);
        connection.OnPlaintext(Frame(Http2FrameType.Headers,
            (byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.Padded | Http2FrameFlag.Priority),
            streamId, payload));
        Assert.AreEqual(1, sink.Headers.Count);
        Assert.AreEqual(200, sink.Headers[0].Status);
    }

    [TestMethod]
    public void PaddedData_StripsPaddingAndCountsWholePayloadForFlowControl()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var streamId));
        _ = connection.TakeOutput();

        var payload = new byte[] { 2, (byte)'o', (byte)'k', 0, 0 };
        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.Padded, streamId, payload));
        Assert.AreEqual(1, sink.Data.Count);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(sink.Data[0].Data));
        var frames = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(5, frames[0].Increment);
        Assert.AreEqual(5, frames[1].Increment);
    }

    [TestMethod]
    public void Ping_EchoesPayloadAndIgnoresAck()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.Ping, 0, 0, "12345678"u8));
        var frames = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(1, frames.Count);
        Assert.AreEqual(Http2FrameType.Ping, frames[0].Type);
        Assert.AreEqual((byte)Http2FrameFlag.Ack, frames[0].Flags);
        Assert.AreEqual("12345678", Encoding.ASCII.GetString(frames[0].Payload));

        connection.OnPlaintext(Frame(Http2FrameType.Ping, (byte)Http2FrameFlag.Ack, 0, "12345678"u8));
        Assert.IsFalse(connection.HasOutput);
    }

    [TestMethod]
    public void Settings_UpdatesPeerValuesAcksAndLimitsStreams()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        connection.OnPlaintext(Frame(Http2FrameType.Settings, 0, 0, SettingsPayload(
            (3, 1), (4, 1000), (5, 32_768), (1, 4096), (2, 0), (6, 65_536))));
        Assert.AreEqual(1, connection.MaxConcurrentStreams);
        Assert.AreEqual(1000, connection.PeerInitialWindowSize);
        Assert.AreEqual(32_768, connection.PeerMaxFrameSize);
        var ack = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(Http2FrameType.Settings, ack[0].Type);
        Assert.AreEqual((byte)Http2FrameFlag.Ack, ack[0].Flags);
        Assert.AreEqual(0, ack[0].Payload.Length);

        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var first));
        Assert.AreEqual(1, first);
        Assert.IsFalse(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out _));

        connection.OnPlaintext(Frame(Http2FrameType.RstStream, 0, first, new byte[] { 0, 0, 0, 8 }));
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var second));
        Assert.AreEqual(3, second);
        _ = connection.TakeOutput();

        connection.OnPlaintext(Frame(Http2FrameType.Settings, (byte)Http2FrameFlag.Ack, 0, ReadOnlySpan<byte>.Empty));
        Assert.IsFalse(connection.HasOutput);
    }

    [TestMethod]
    public void WindowUpdate_AdjustsWindowsAndInitialSettingDelta()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var streamId));
        _ = connection.TakeOutput();

        connection.OnPlaintext(Frame(Http2FrameType.WindowUpdate, 0, 0, Increment(100)));
        Assert.AreEqual(65_635, connection.ConnectionSendWindow);
        connection.OnPlaintext(Frame(Http2FrameType.WindowUpdate, 0, streamId, Increment(500)));
        Assert.AreEqual(66_035, connection.StreamSendWindow(streamId));
        connection.OnPlaintext(Frame(Http2FrameType.WindowUpdate, 0, 9999, Increment(10)));
        Assert.AreEqual(0, connection.StreamSendWindow(9999));

        connection.OnPlaintext(Frame(Http2FrameType.Settings, 0, 0, SettingsPayload((4, 2000))));
        Assert.AreEqual(2_500, connection.StreamSendWindow(streamId));
    }

    [TestMethod]
    public void RstStream_NotifiesAndRemovesStream()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        Assert.IsTrue(connection.TryOpenStream(
            "GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var streamId));
        connection.OnPlaintext(Frame(Http2FrameType.RstStream, 0, streamId, new byte[] { 0, 0, 0, 8 }));
        Assert.AreEqual(1, sink.Resets.Count);
        Assert.AreEqual(streamId, sink.Resets[0].StreamId);
        Assert.AreEqual(8, sink.Resets[0].ErrorCode);
        Assert.AreEqual(0, connection.ActiveStreams);
    }

    [TestMethod]
    public void GoAway_AbortsStreamsAboveLastIdAndClosesWhenDrained()
    {
        using var connection = new H3OneThreadH2Connection();
        var first = new RecordingSink();
        var second = new RecordingSink();
        connection.TryOpenStream("GET", "https", "example.test", "/1", Array.Empty<(string, string)>(), first, out var id1);
        connection.TryOpenStream("GET", "https", "example.test", "/2", Array.Empty<(string, string)>(), second, out var id3);
        _ = connection.TakeOutput();

        var payload = new byte[8];
        payload[3] = (byte)id1;
        connection.OnPlaintext(Frame(Http2FrameType.GoAway, 0, 0, payload));
        Assert.IsTrue(connection.IsDraining);
        Assert.AreEqual(id1, connection.GoAwayLastStreamId);
        Assert.AreEqual(1, second.Resets.Count);
        Assert.AreEqual(id3, second.Resets[0].StreamId);
        Assert.AreEqual(1, connection.ActiveStreams);
        Assert.IsFalse(connection.IsClosed);
        Assert.IsFalse(connection.TryOpenStream(
            "GET", "https", "example.test", "/3", Array.Empty<(string, string)>(), first, out _));
        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id1, "x"u8));
        Assert.IsTrue(connection.IsClosed);
    }

    [TestMethod]
    public void GoAwayWithLastIdKeepsEarlierStreamUntilEnd()
    {
        using var connection = new H3OneThreadH2Connection();
        var first = new RecordingSink();
        var second = new RecordingSink();
        connection.TryOpenStream("GET", "https", "example.test", "/1", Array.Empty<(string, string)>(), first, out var id1);
        connection.TryOpenStream("GET", "https", "example.test", "/2", Array.Empty<(string, string)>(), second, out _);
        _ = connection.TakeOutput();

        var payload = new byte[8];
        payload[3] = (byte)(id1 + 2);
        connection.OnPlaintext(Frame(Http2FrameType.GoAway, 0, 0, payload));
        Assert.AreEqual(0, second.Resets.Count);
        Assert.AreEqual(0, first.Resets.Count);
        Assert.AreEqual(2, connection.ActiveStreams);
        Assert.IsFalse(connection.IsClosed);

        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id1, "a"u8));
        connection.OnPlaintext(Frame(Http2FrameType.Data, (byte)Http2FrameFlag.EndStream, id1 + 2, "b"u8));
        Assert.AreEqual(0, connection.ActiveStreams);
        Assert.IsTrue(connection.IsClosed);
    }

    [TestMethod]
    public void GoAwayWithErrorClosesAndResetsRemaining()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        connection.TryOpenStream("GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var id);
        _ = connection.TakeOutput();
        var payload = new byte[8];
        payload[3] = (byte)id;
        payload[7] = 2;
        connection.OnPlaintext(Frame(Http2FrameType.GoAway, 0, 0, payload));
        Assert.IsTrue(connection.IsClosed);
        Assert.AreEqual(0, connection.ActiveStreams);
    }

    [TestMethod]
    public void UnknownStreamHeadersAreDecodedButDiscarded()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.Headers,
            (byte)Http2FrameFlag.EndHeaders, 55, HpackResponse(200)));
        Assert.IsFalse(connection.IsClosed);
        Assert.AreEqual(0, connection.ActiveStreams);
        Assert.IsFalse(connection.HasOutput);
    }

    [TestMethod]
    public void ProtocolViolations_FailConnectionWithGoAway()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.Settings, 0, 1, SettingsPayload((3, 1))));
        Assert.IsTrue(connection.IsClosed);
        var frames = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(Http2FrameType.GoAway, frames[0].Type);
        Assert.AreEqual(1, ErrorCodeOf(frames[0].Payload));
    }

    [TestMethod]
    public void OversizedIncomingFrame_FailsWithFrameSizeError()
    {
        using var connection = new H3OneThreadH2Connection();
        Span<byte> header = stackalloc byte[9];
        H3OneThreadH2Connection.WriteFrameHeader(header, 16_385, Http2FrameType.Data, 0, 1);
        connection.OnPlaintext(header);
        Assert.IsTrue(connection.IsClosed);
        var frames = ParseFrames(connection.TakeOutput());
        Assert.AreEqual(Http2FrameType.GoAway, frames[0].Type);
        Assert.AreEqual(6, ErrorCodeOf(frames[0].Payload));
    }

    [TestMethod]
    public void ContinuationWithoutHeadersOrForWrongStream_FailsConnection()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.Continuation, (byte)Http2FrameFlag.EndHeaders, 1, "x"u8));
        Assert.IsTrue(connection.IsClosed);

        using var second = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        second.TryOpenStream("GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out var id);
        _ = second.TakeOutput();
        var block = HpackResponse(200);
        second.OnPlaintext(Frame(Http2FrameType.Headers, 0, id, block.AsSpan(0, 1)));
        second.OnPlaintext(Frame(Http2FrameType.Continuation, (byte)Http2FrameFlag.EndHeaders, id + 2, block.AsSpan(1)));
        Assert.IsTrue(second.IsClosed);
    }

    [TestMethod]
    public void ZeroWindowUpdateAndFlowControlOverflow_FailConnection()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.WindowUpdate, 0, 0, new byte[] { 0, 0, 0, 0 }));
        Assert.IsTrue(connection.IsClosed);

        using var overflow = new H3OneThreadH2Connection();
        overflow.OnPlaintext(Frame(Http2FrameType.WindowUpdate, 0, 0, Increment(0x7fff_ffff)));
        Assert.IsTrue(overflow.IsClosed);
    }

    [TestMethod]
    public void PriorityFrame_IsAcceptedOnlyWithValidLength()
    {
        using var connection = new H3OneThreadH2Connection();
        connection.OnPlaintext(Frame(Http2FrameType.Priority, 0, 1, new byte[] { 0, 0, 0, 0, 16 }));
        Assert.IsFalse(connection.IsClosed);
        connection.OnPlaintext(Frame(Http2FrameType.Priority, 0, 1, new byte[] { 0, 0 }));
        Assert.IsTrue(connection.IsClosed);
    }

    [TestMethod]
    public void Dispose_IsIdempotentAndRejectsUse()
    {
        var connection = new H3OneThreadH2Connection();
        connection.Dispose();
        connection.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => connection.Start());
        Assert.ThrowsExactly<ObjectDisposedException>(() => connection.OnPlaintext("x"u8));
    }

    [TestMethod]
    public void TakeOutput_JoinsMultipleFrames()
    {
        using var connection = new H3OneThreadH2Connection();
        var sink = new RecordingSink();
        connection.TryOpenStream("GET", "https", "example.test", "/", Array.Empty<(string, string)>(), sink, out _);
        connection.OnPlaintext(Frame(Http2FrameType.Ping, 0, 0, "12345678"u8));
        var output = connection.TakeOutput();
        var frames = ParseFrames(output);
        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual(Http2FrameType.Headers, frames[0].Type);
        Assert.AreEqual(Http2FrameType.Ping, frames[1].Type);
        Assert.IsFalse(connection.HasOutput);
    }

    private static byte[] HpackResponse(int status, params (string Name, string Value)[] headers)
    {
        using var stream = new MemoryStream();
        if (status is >= 200 and <= 299)
        {
            var index = status switch
            {
                200 => 8,
                204 => 9,
                206 => 10,
                _ => 0,
            };
            if (index > 0)
            {
                stream.WriteByte((byte)(0x80 | index));
            }
            else
            {
                WriteLiteral(stream, 8, status.ToString());
            }
        }
        else
        {
            WriteLiteral(stream, 0, ":status");
            WriteString(stream, status.ToString());
        }

        foreach (var (name, value) in headers)
        {
            stream.WriteByte(0x00);
            WriteString(stream, name);
            WriteString(stream, value);
        }

        return stream.ToArray();
    }

    private static void WriteLiteral(Stream stream, int nameIndex, string value)
    {
        stream.WriteByte((byte)nameIndex);
        WriteString(stream, value);
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.WriteByte((byte)bytes.Length);
        stream.Write(bytes);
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

    private static long ErrorCodeOf(byte[] payload) =>
        ((long)payload[4] << 24) | ((long)payload[5] << 16) | ((long)payload[6] << 8) | payload[7];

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
            var increment = payload.Length == 4
                ? ((payload[0] & 0x7f) << 24) | (payload[1] << 16) | (payload[2] << 8) | payload[3]
                : 0;
            frames.Add(new ParsedFrame(type, flags, streamId, payload, increment));
            offset += 9 + length;
        }

        Assert.AreEqual(data.Length, offset);
        return frames;
    }

    private sealed record ParsedFrame(
        Http2FrameType Type, byte Flags, int StreamId, byte[] Payload, int Increment);

    private sealed class RecordingSink : IH3OneThreadH2StreamSink
    {
        public List<(byte[] Qpack, int Status, bool EndStream)> Headers { get; } = new();

        public List<(byte[] Data, bool EndStream)> Data { get; } = new();

        public List<(int StreamId, long ErrorCode)> Resets { get; } = new();

        public void OnHeaders(int streamId, byte[] qpack, int length, int statusCode, bool endStream) =>
            Headers.Add((qpack.AsSpan(0, length).ToArray(), statusCode, endStream));

        public void OnData(int streamId, ReadOnlySpan<byte> payload, bool endStream) =>
            Data.Add((payload.ToArray(), endStream));

        public void OnReset(int streamId, long errorCode) => Resets.Add((streamId, errorCode));
    }

    private sealed class RecordingHeaderListener : IHeaderListener
    {
        public List<(string Name, string Value)> Seen { get; } = new();

        public void AddHeader(ByteString name, ByteString value, bool sensitive)
        {
            _ = sensitive;
            Seen.Add((Encoding.ASCII.GetString(name.Span), Encoding.ASCII.GetString(value.Span)));
        }
    }
}
