using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers <see cref="H2H1InlineConnectionState" />, the loop-local connection-level state for one
///     admitted H2→H1c inline connection: client preface validation, SETTINGS and WINDOW_UPDATE into the
///     non-blocking flow ledger, PING ACK, GOAWAY draining, RST_STREAM release, and the single-threaded
///     HPACK decoder. All frames are fed as byte buffers; no sockets are used.
/// </summary>
[TestClass]
public class H2H1InlineConnectionStateTests
{
    private sealed class RecordingSink : IH2H1InlineControlSink
    {
        internal List<byte[]> Frames { get; } = new();

        public void WriteControlFrame(ReadOnlySpan<byte> frame) => Frames.Add(frame.ToArray());
    }

    private sealed class RecordingHeaderListener : IHeaderListener
    {
        internal List<(string Name, string Value)> Headers { get; } = new();

        public bool RetainsHeaderBuffers => false;

        public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
            Headers.Add((Encoding.ASCII.GetString(name.Span), Encoding.ASCII.GetString(value.Span)));
    }

    private static H2H1InlineConnectionState CreateState(
        out RecordingSink sink,
        int maxConcurrentStreams = 8,
        int maxDecodedHeaderListBytes = H2H1InlineConnectionState.BufferBytes)
    {
        sink = new RecordingSink();
        return new H2H1InlineConnectionState(sink, maxConcurrentStreams, maxDecodedHeaderListBytes);
    }

    private static byte[] Frame(Http2FrameType type, Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];
        Http2FrameHeader.Write(frame, payload.Length, type, flags, streamId);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static byte[] HeaderOnlyFrame(Http2FrameType type, Http2FrameFlag flags, int streamId, int length)
    {
        var frame = new byte[9];
        Http2FrameHeader.Write(frame, length, type, flags, streamId);
        return frame;
    }

    private static byte[] SettingPayload(Http2SettingsId id, uint value)
    {
        var payload = new byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)id);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(2), value);
        return payload;
    }

    private static byte[] WindowUpdatePayload(int increment)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)increment);
        return payload;
    }

    private static byte[] GoAwayPayload(int lastStreamId, Http2ErrorCode errorCode)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)lastStreamId);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4), (uint)errorCode);
        return payload;
    }

    private static byte[] RstStreamPayload(Http2ErrorCode errorCode)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)errorCode);
        return payload;
    }

    [TestMethod]
    public void Feed_ValidClientPreface_IsAcceptedAndSendsServerSettings()
    {
        using var state = CreateState(out var sink, maxConcurrentStreams: 16);

        state.Feed(H2H1InlineConnectionState.ClientPreface);

        Assert.IsTrue(state.IsPrefaceAccepted);
        Assert.IsFalse(state.IsFailed);
        Assert.AreEqual(1, sink.Frames.Count);
        var frame = sink.Frames[0];
        Assert.AreEqual(15, frame.Length);
        Assert.AreEqual(0, frame[0]);
        Assert.AreEqual(0, frame[1]);
        Assert.AreEqual(6, frame[2]);
        Assert.AreEqual((byte)Http2FrameType.Settings, frame[3]);
        Assert.AreEqual(0, frame[4]);
        Assert.AreEqual(0, frame[5]);
        Assert.AreEqual(0, frame[6]);
        Assert.AreEqual(0, frame[7]);
        Assert.AreEqual(0, frame[8]);
        Assert.AreEqual(0, frame[9]);
        Assert.AreEqual((byte)Http2SettingsId.MaxConcurrentStreams, frame[10]);
        Assert.AreEqual(0, frame[11]);
        Assert.AreEqual(0, frame[12]);
        Assert.AreEqual(0, frame[13]);
        Assert.AreEqual(16, frame[14]);
    }

    [TestMethod]
    public void IsValidClientPreface_RejectsTruncatedAndWrongPrefaces()
    {
        Assert.IsTrue(H2H1InlineConnectionState.IsValidClientPreface(H2H1InlineConnectionState.ClientPreface));
        Assert.IsFalse(H2H1InlineConnectionState.IsValidClientPreface("PRI * HTTP/2.0\r\n\r\nSM\r\n\r"u8),
            "A truncated preface must be rejected.");
        Assert.IsFalse(H2H1InlineConnectionState.IsValidClientPreface("PRI * HTTP/2.0\r\n\r\nSM\r\n\rX"u8),
            "A wrong preface byte must be rejected.");
    }

    [TestMethod]
    public void Feed_SplitClientPreface_IsNotAcceptedUntilTheLastByte()
    {
        using var state = CreateState(out var sink);
        var preface = H2H1InlineConnectionState.ClientPreface;

        state.Feed(preface.Slice(0, 10));

        Assert.IsFalse(state.IsPrefaceAccepted, "A partial preface must not be accepted yet.");
        Assert.AreEqual(0, sink.Frames.Count);

        state.Feed(preface.Slice(10));

        Assert.IsTrue(state.IsPrefaceAccepted);
        Assert.AreEqual(1, sink.Frames.Count);
    }

    [TestMethod]
    public void Feed_WrongClientPreface_FailsConnectionWithProtocolErrorAndGoAway()
    {
        using var state = CreateState(out var sink);

        state.Feed("PRI * HTTP/2.0\r\n\r\nSM\r\n\rX"u8);

        Assert.IsTrue(state.IsFailed);
        Assert.IsFalse(state.IsPrefaceAccepted);
        Assert.AreEqual(Http2ErrorCode.ProtocolError, state.FailureErrorCode);
        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, state.AdmitStream(1, "GET".AsSpan()),
            "A failed connection must refuse new streams.");
        Assert.AreEqual(1, sink.Frames.Count);
        var frame = sink.Frames[0];
        Assert.AreEqual(17, frame.Length);
        Assert.AreEqual(8, frame[2]);
        Assert.AreEqual((byte)Http2FrameType.GoAway, frame[3]);
        Assert.AreEqual(0, frame[4]);
        Assert.AreEqual(0, frame[8]);
        Assert.AreEqual(0, frame[13]);
        Assert.AreEqual(0, frame[14]);
        Assert.AreEqual(0, frame[15]);
        Assert.AreEqual((byte)Http2ErrorCode.ProtocolError, frame[16]);
    }

    [TestMethod]
    public void Feed_SettingsInitialWindowSize_AppliesToFlowAndSendsSettingsAck()
    {
        using var state = CreateState(out var sink);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(1, "GET".AsSpan()));
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();

        state.Feed(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0,
            SettingPayload(Http2SettingsId.InitialWindowSize, 32768)));

        Assert.IsFalse(state.IsFailed);
        Assert.AreEqual(32768, state.Flow.InitialStreamWindow);
        Assert.AreEqual(32768L, state.Flow.StreamWindow(1));
        Assert.AreEqual(1, sink.Frames.Count);
        var ack = sink.Frames[0];
        Assert.AreEqual(9, ack.Length);
        Assert.AreEqual(0, ack[2]);
        Assert.AreEqual((byte)Http2FrameType.Settings, ack[3]);
        Assert.AreEqual((byte)Http2FrameFlag.Ack, ack[4]);
        Assert.AreEqual(0, ack[8]);
    }

    [TestMethod]
    public void Feed_SettingsAck_MarksAcknowledgedWithoutReplying()
    {
        using var state = CreateState(out var sink);
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();

        state.Feed(Frame(Http2FrameType.Settings, Http2FrameFlag.Ack, 0, ReadOnlySpan<byte>.Empty));

        Assert.IsFalse(state.IsFailed);
        Assert.IsTrue(state.SettingsAcknowledged);
        Assert.AreEqual(0, sink.Frames.Count);
    }

    [TestMethod]
    public void Feed_WindowUpdate_GrantsCreditAndClearsFlowBlocked()
    {
        using var state = CreateState(out var sink);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(1, "GET".AsSpan()));
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();

        Assert.AreEqual(40000, state.Flow.TryReservePartial(1, 40000));
        Assert.AreEqual(25535, state.Flow.TryReservePartial(1, 30000));
        Assert.IsTrue(state.Flow.FlowBlocked(1), "Draining both windows must mark the stream flow-blocked.");

        state.Feed(Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, 1, WindowUpdatePayload(16384)));
        Assert.IsTrue(state.Flow.FlowBlocked(1), "The connection window is still closed, so the stream stays blocked.");
        Assert.AreEqual(16384L, state.Flow.StreamWindow(1));

        state.Feed(Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, 0, WindowUpdatePayload(4096)));
        Assert.IsFalse(state.IsFailed);
        Assert.IsFalse(state.Flow.FlowBlocked(1), "Opening the connection window must resume the stream inline.");
        Assert.AreEqual(4096L, state.Flow.ConnectionWindow);
        Assert.AreEqual(0, sink.Frames.Count);
    }

    [TestMethod]
    public void Feed_Ping_ProducesPingAckWithSamePayload()
    {
        using var state = CreateState(out var sink);
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();
        var pingPayload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        state.Feed(Frame(Http2FrameType.Ping, (Http2FrameFlag)0, 0, pingPayload));

        Assert.IsFalse(state.IsFailed);
        Assert.AreEqual(1, sink.Frames.Count);
        var ack = sink.Frames[0];
        Assert.AreEqual(17, ack.Length);
        Assert.AreEqual(8, ack[2]);
        Assert.AreEqual((byte)Http2FrameType.Ping, ack[3]);
        Assert.AreEqual((byte)Http2FrameFlag.Ack, ack[4]);
        Assert.AreEqual(0, ack[8]);
        CollectionAssert.AreEqual(pingPayload, ack[9..]);

        state.Feed(Frame(Http2FrameType.Ping, Http2FrameFlag.Ack, 0, pingPayload));
        Assert.AreEqual(1, sink.Frames.Count, "A PING ACK must not be answered.");
    }

    [TestMethod]
    public void Feed_GoAway_StopsNewAdmissionsAndKeepsInFlightStreams()
    {
        using var state = CreateState(out var sink);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(1, "GET".AsSpan()));
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();

        state.Feed(Frame(Http2FrameType.GoAway, (Http2FrameFlag)0, 0, GoAwayPayload(1, Http2ErrorCode.NoError)));

        Assert.IsFalse(state.IsFailed);
        Assert.IsTrue(state.IsDraining);
        Assert.AreEqual(1, state.GoAwayLastStreamId);
        Assert.AreEqual(Http2ErrorCode.NoError, state.GoAwayErrorCode);
        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, state.AdmitStream(3, "GET".AsSpan()),
            "GOAWAY must stop admitting new streams.");
        Assert.AreEqual(1, state.Admission.ActiveStreams, "In-flight streams stay admitted while draining.");
        Assert.AreEqual(1, state.Flow.TrackedStreamCount, "In-flight flow tracking stays intact while draining.");
        Assert.AreEqual(0, sink.Frames.Count);

        state.Feed(Frame(Http2FrameType.GoAway, (Http2FrameFlag)0, 0, GoAwayPayload(0, Http2ErrorCode.Cancel)));
        Assert.AreEqual(0, state.GoAwayLastStreamId, "A later GOAWAY must lower the recorded last stream id.");
        Assert.AreEqual(Http2ErrorCode.Cancel, state.GoAwayErrorCode);
    }

    [TestMethod]
    public void Feed_RstStream_ReleasesNamedStreamFromAdmissionAndFlow()
    {
        using var state = CreateState(out var sink);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(1, "GET".AsSpan()));
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();
        Assert.AreEqual(H2H1InlineFlow.InitialWindowSize,
            state.Flow.TryReservePartial(1, H2H1InlineFlow.InitialWindowSize + 1));
        Assert.IsTrue(state.Flow.FlowBlocked(1));

        state.Feed(Frame(Http2FrameType.RstStream, (Http2FrameFlag)0, 1, RstStreamPayload(Http2ErrorCode.Cancel)));

        Assert.IsFalse(state.IsFailed);
        Assert.AreEqual(0, state.Admission.ActiveStreams);
        Assert.AreEqual(0, state.Flow.TrackedStreamCount);
        Assert.IsFalse(state.Flow.FlowBlocked(1));
        Assert.AreEqual(0, sink.Frames.Count);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(3, "GET".AsSpan()),
            "The released slot must be available to a new stream.");
    }

    [TestMethod]
    public void Feed_WindowUpdateOverflow_FailsConnectionOrResetsStreamAsAppropriate()
    {
        using (var state = CreateState(out var sink))
        {
            state.Feed(H2H1InlineConnectionState.ClientPreface);
            sink.Frames.Clear();

            state.Feed(Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, 0, WindowUpdatePayload(int.MaxValue)));

            Assert.IsTrue(state.IsFailed);
            Assert.AreEqual(Http2ErrorCode.FlowControlError, state.FailureErrorCode);
            Assert.AreEqual(1, sink.Frames.Count);
            Assert.AreEqual((byte)Http2FrameType.GoAway, sink.Frames[0][3]);
            Assert.AreEqual((byte)Http2ErrorCode.FlowControlError, sink.Frames[0][16]);
        }

        using (var state = CreateState(out var sink))
        {
            Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(1, "GET".AsSpan()));
            state.Feed(H2H1InlineConnectionState.ClientPreface);
            sink.Frames.Clear();

            state.Feed(Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, 1, WindowUpdatePayload(int.MaxValue)));

            Assert.IsFalse(state.IsFailed);
            Assert.AreEqual(0, state.Admission.ActiveStreams);
            Assert.AreEqual(0, state.Flow.TrackedStreamCount);
            Assert.AreEqual(1, sink.Frames.Count);
            var reset = sink.Frames[0];
            Assert.AreEqual(13, reset.Length);
            Assert.AreEqual((byte)Http2FrameType.RstStream, reset[3]);
            Assert.AreEqual(1, reset[8]);
            Assert.AreEqual((byte)Http2ErrorCode.FlowControlError, reset[12]);
        }
    }

    [TestMethod]
    public void Feed_SettingsInitialWindowOverflowOnOpenStream_FailsWithFlowControlError()
    {
        using var state = CreateState(out var sink);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(1, "GET".AsSpan()));
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();
        state.Feed(Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, 1, WindowUpdatePayload(1)));
        Assert.IsFalse(state.IsFailed);

        state.Feed(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0,
            SettingPayload(Http2SettingsId.InitialWindowSize, int.MaxValue)));

        Assert.IsTrue(state.IsFailed);
        Assert.AreEqual(Http2ErrorCode.FlowControlError, state.FailureErrorCode);
    }

    [TestMethod]
    public void Feed_MalformedControlFrames_FailConnectionWithTheAppropriateError()
    {
        var cases = new (string Name, byte[] Frame, Http2ErrorCode Expected)[]
        {
            ("settings-stream-id",
                Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 1, ReadOnlySpan<byte>.Empty),
                Http2ErrorCode.ProtocolError),
            ("settings-length",
                Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, new byte[5]),
                Http2ErrorCode.ProtocolError),
            ("settings-ack-payload",
                Frame(Http2FrameType.Settings, Http2FrameFlag.Ack, 0, new byte[6]),
                Http2ErrorCode.FrameSizeError),
            ("settings-initial-window-over-int",
                Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0,
                    SettingPayload(Http2SettingsId.InitialWindowSize, 0x80000000u)),
                Http2ErrorCode.FlowControlError),
            ("window-update-length",
                Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, 0, new byte[3]),
                Http2ErrorCode.FrameSizeError),
            ("window-update-zero",
                Frame(Http2FrameType.WindowUpdate, (Http2FrameFlag)0, 0, new byte[4]),
                Http2ErrorCode.ProtocolError),
            ("ping-length",
                Frame(Http2FrameType.Ping, (Http2FrameFlag)0, 0, new byte[7]),
                Http2ErrorCode.FrameSizeError),
            ("ping-stream-id",
                Frame(Http2FrameType.Ping, (Http2FrameFlag)0, 1, new byte[8]),
                Http2ErrorCode.FrameSizeError),
            ("rst-stream-zero",
                Frame(Http2FrameType.RstStream, (Http2FrameFlag)0, 0, new byte[4]),
                Http2ErrorCode.FrameSizeError),
            ("rst-stream-length",
                Frame(Http2FrameType.RstStream, (Http2FrameFlag)0, 1, new byte[3]),
                Http2ErrorCode.FrameSizeError),
            ("goaway-stream-id",
                Frame(Http2FrameType.GoAway, (Http2FrameFlag)0, 1, new byte[8]),
                Http2ErrorCode.FrameSizeError),
            ("goaway-length",
                Frame(Http2FrameType.GoAway, (Http2FrameFlag)0, 0, new byte[7]),
                Http2ErrorCode.FrameSizeError),
            ("frame-too-large",
                HeaderOnlyFrame(Http2FrameType.Settings, (Http2FrameFlag)0, 0,
                    H2H1InlineConnectionState.MaxReceiveFramePayloadBytes + 1),
                Http2ErrorCode.FrameSizeError)
        };

        foreach (var (name, frame, expected) in cases)
        {
            using var state = CreateState(out var sink);
            state.Feed(H2H1InlineConnectionState.ClientPreface);
            sink.Frames.Clear();

            state.Feed(frame);

            Assert.IsTrue(state.IsFailed, name);
            Assert.AreEqual(expected, state.FailureErrorCode, name);
            Assert.AreEqual(1, sink.Frames.Count, name);
            Assert.AreEqual((byte)Http2FrameType.GoAway, sink.Frames[0][3], name);
        }
    }

    [TestMethod]
    public void Feed_UnknownFrameType_IsIgnored()
    {
        using var state = CreateState(out var sink);
        state.Feed(H2H1InlineConnectionState.ClientPreface);
        sink.Frames.Clear();

        state.Feed(Frame((Http2FrameType)0x0a, (Http2FrameFlag)0, 0, ReadOnlySpan<byte>.Empty));

        Assert.IsFalse(state.IsFailed);
        Assert.AreEqual(0, sink.Frames.Count);
    }

    [TestMethod]
    public void AdmitStream_ConnectOrDuplicate_IsRefusedWithoutRegisteringFlow()
    {
        using var state = CreateState(out _);

        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, state.AdmitStream(1, "CONNECT".AsSpan()));
        Assert.AreEqual(0, state.Flow.TrackedStreamCount);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, state.AdmitStream(3, "GET".AsSpan()));
        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, state.AdmitStream(3, "GET".AsSpan()));
        Assert.AreEqual(1, state.Flow.TrackedStreamCount);
    }

    [TestMethod]
    public void TryDecodeHeaderBlock_DecodesStaticIndexedHeaders()
    {
        using var state = CreateState(out _);
        var listener = new RecordingHeaderListener();

        var decoded = state.TryDecodeHeaderBlock(new byte[] { 0x82, 0x84, 0x87 }, listener);

        Assert.IsTrue(decoded);
        Assert.AreEqual(3, listener.Headers.Count);
        Assert.AreEqual((":method", "GET"), listener.Headers[0]);
        Assert.AreEqual((":path", "/"), listener.Headers[1]);
        Assert.AreEqual((":scheme", "https"), listener.Headers[2]);
    }

    [TestMethod]
    public void TryDecodeHeaderBlock_MalformedOrOversizedBlock_ReturnsFalse()
    {
        using (var state = CreateState(out _))
        {
            Assert.IsFalse(state.TryDecodeHeaderBlock(new byte[] { 0x80 }, new RecordingHeaderListener()),
                "An illegal HPACK index must be rejected.");
        }

        using (var state = CreateState(out _, maxDecodedHeaderListBytes: 8))
        {
            Assert.IsFalse(state.TryDecodeHeaderBlock(new byte[] { 0x82 }, new RecordingHeaderListener()),
                "A header list past the configured ceiling must be rejected.");
        }
    }

    [TestMethod]
    public void TryDecodeHeaderBlock_NullListenerOrFailedConnection_ReturnsFalse()
    {
        using (var state = CreateState(out _))
        {
            Assert.IsFalse(state.TryDecodeHeaderBlock(new byte[] { 0x82 }, null!));
        }

        using (var state = CreateState(out _))
        {
            state.Feed("PRI * HTTP/2.0\r\n\r\nSM\r\n\rX"u8);
            Assert.IsFalse(state.TryDecodeHeaderBlock(new byte[] { 0x82 }, new RecordingHeaderListener()));
        }
    }

    [TestMethod]
    public void Dispose_IsIdempotentAndFeedAfterDisposeIsIgnored()
    {
        var state = CreateState(out var sink);

        state.Dispose();
        state.Dispose();
        state.Feed(H2H1InlineConnectionState.ClientPreface);

        Assert.IsFalse(state.IsPrefaceAccepted);
        Assert.AreEqual(0, sink.Frames.Count);
    }
}
