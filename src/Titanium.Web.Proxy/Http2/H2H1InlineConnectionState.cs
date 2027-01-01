using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Titanium.Web.Proxy.Http2.Hpack;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Receives control frames written inline by <see cref="H2H1InlineConnectionState" />. Implementations
///     run on the owning loop thread only; the span is valid only for the duration of the call.
/// </summary>
internal interface IH2H1InlineControlSink
{
    void WriteControlFrame(ReadOnlySpan<byte> frame);
}

/// <summary>
///     Loop-local connection-level HTTP/2 state for one admitted H2→H1c inline connection (RFC 9113 §3.5).
///     It validates the client preface, applies SETTINGS and WINDOW_UPDATE frames to the
///     <see cref="H2H1InlineFlow" /> send-credit ledger, answers PING, drains on GOAWAY while keeping
///     in-flight streams, releases streams on RST_STREAM, and owns the connection's single-threaded
///     <see cref="Decoder" />. The owning shard thread is the only thread that calls it: there are no
///     locks and no shared collections. Buffers are small-object-heap allocations no larger than 65,536
///     bytes; it never uses <c>System.IO.Pipelines</c> and never allocates on the large-object heap.
/// </summary>
internal sealed class H2H1InlineConnectionState : IDisposable
{
    /// <summary>Largest receive buffer, the shared pool's 64 KiB small-object-heap bucket.</summary>
    internal const int BufferBytes = 65_536;

    /// <summary>RFC 9113 §6.5.2 default maximum frame size advertised by this endpoint.</summary>
    internal const int MaxReceiveFramePayloadBytes = 16_384;

    private const int FrameHeaderBytes = Http2WireBufferPool.FrameHeaderBytes;
    private const int GoAwayPayloadBytes = 8;
    private const int PingPayloadBytes = 8;
    private const int RstStreamPayloadBytes = 4;
    private const int SettingBytes = 6;

    /// <summary>The 24-byte client connection preface (RFC 9113 §3.4).</summary>
    internal static ReadOnlySpan<byte> ClientPreface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

    private static readonly IH2H1InlineOriginSink NullOriginSink = new NullSink();

    private sealed class NullSink : IH2H1InlineOriginSink
    {
        public void Write(ReadOnlySpan<byte> data)
        {
        }
    }

    private readonly IH2H1InlineControlSink sink;
    private readonly H2H1InlineStreamAdmission admission;
    private readonly H2H1InlineFlow flow;
    private readonly Decoder decoder;
    private readonly Func<int, IH2H1InlineOriginSink?>? originSinkFactory;
    private readonly Action<int>? streamTeardown;
    private readonly Dictionary<int, H2H1InlineRequestBody> inboundBodies = new();
    private readonly HashSet<int> headRequests = new();
    private byte[]? receive = Http2WireBufferPool.Shared.Rent(BufferBytes);
    private byte[]? headerBlock;
    private int headerBlockLength;
    private int headerBlockStreamId;
    private Http2FrameFlag headerBlockFlags;
    private bool collectingHeaders;
    private int lastClientStreamId;
    private int filled;
    private int prefaceOffset;
    private bool prefaceAccepted;
    private bool failed;
    private Http2ErrorCode failureError;
    private bool settingsAcknowledged;
    private bool draining;
    private int goAwayLastStreamId = -1;
    private Http2ErrorCode goAwayErrorCode;

    internal H2H1InlineConnectionState(
        IH2H1InlineControlSink sink,
        int maxConcurrentStreams,
        int maxDecodedHeaderListBytes = BufferBytes,
        Func<int, IH2H1InlineOriginSink?>? originSinkFactory = null,
        Action<int>? streamTeardown = null)
    {
        this.sink = sink;
        this.originSinkFactory = originSinkFactory;
        this.streamTeardown = streamTeardown;
        admission = new H2H1InlineStreamAdmission(maxConcurrentStreams);
        flow = new H2H1InlineFlow();
        decoder = new Decoder(maxDecodedHeaderListBytes, 4096);
    }

    /// <summary>Send-credit ledger driven by the peer's SETTINGS and WINDOW_UPDATE frames.</summary>
    internal H2H1InlineFlow Flow => flow;

    /// <summary>Concurrent-stream admission gate used for new client streams.</summary>
    internal H2H1InlineStreamAdmission Admission => admission;

    internal bool IsPrefaceAccepted => prefaceAccepted;

    internal bool IsFailed => failed;

    internal Http2ErrorCode FailureErrorCode => failureError;

    internal bool SettingsAcknowledged => settingsAcknowledged;

    internal bool IsDraining => draining;

    internal int GoAwayLastStreamId => goAwayLastStreamId;

    internal Http2ErrorCode GoAwayErrorCode => goAwayErrorCode;

    /// <summary>Whether <paramref name="candidate" /> is exactly the 24-byte client connection preface.</summary>
    internal static bool IsValidClientPreface(ReadOnlySpan<byte> candidate) =>
        candidate.Length == ClientPreface.Length && candidate.SequenceEqual(ClientPreface);

    /// <summary>
    ///     Admits a new client stream when the connection is not draining or failed, registering its send
    ///     window in <see cref="Flow" />. Returns <see cref="H2H1InlineAdmissionDecision.RefusedStream" />
    ///     when the stream is refused; the caller writes RST_STREAM(REFUSED_STREAM) for that stream only.
    /// </summary>
    internal H2H1InlineAdmissionDecision AdmitStream(int streamId, ReadOnlySpan<char> method)
    {
        if (failed || draining)
            return H2H1InlineAdmissionDecision.RefusedStream;

        var decision = admission.TryAdmit(streamId, method);
        if (decision == H2H1InlineAdmissionDecision.Admitted)
            flow.RegisterStream(streamId);

        return decision;
    }

    /// <summary>Releases a completed or reset stream from admission, flow tracking and inbound bodies.</summary>
    internal void ReleaseStream(int streamId)
    {
        admission.Release(streamId);
        flow.RemoveStream(streamId);
        inboundBodies.Remove(streamId);
        headRequests.Remove(streamId);
    }

    /// <summary>Gets the inbound request body state for <paramref name="streamId" />, if any.</summary>
    internal bool TryGetRequestBody(int streamId, out H2H1InlineRequestBody body) =>
        inboundBodies.TryGetValue(streamId, out body!);

    /// <summary>Whether the initial request on <paramref name="streamId" /> used the HEAD method.</summary>
    internal bool IsHeadRequest(int streamId) =>
        streamId != 0 && headRequests.Contains(streamId);

    /// <summary>
    ///     Decodes one complete header block with this connection's decoder. Returns <see langword="false" />
    ///     when the block is malformed or truncated past the configured header-list ceiling.
    /// </summary>
    internal bool TryDecodeHeaderBlock(ReadOnlySpan<byte> headerBlock, IHeaderListener listener)
    {
        if (failed || listener is null)
            return false;

        try
        {
            decoder.Decode(headerBlock, listener);
            return !decoder.EndHeaderBlock();
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Feeds decrypted client plaintext: consumes the preface, then parses every complete frame it
    ///     contains. Partial frames stay buffered until the rest arrives. On a connection error the state
    ///     marks itself failed and emits GOAWAY once; later calls are ignored.
    /// </summary>
    internal void Feed(ReadOnlySpan<byte> plaintext)
    {
        var buffer = receive;
        if (failed || buffer is null || plaintext.IsEmpty)
            return;

        if (!prefaceAccepted)
        {
            if (!ConsumePreface(plaintext, out var consumed))
                return;

            if (!prefaceAccepted)
                return;

            plaintext = plaintext.Slice(consumed);
            if (plaintext.IsEmpty)
                return;
        }

        var offset = 0;
        while (offset < plaintext.Length && !failed)
        {
            var space = buffer.Length - filled;
            if (space <= 0)
            {
                FailConnection(Http2ErrorCode.FrameSizeError);
                return;
            }

            var take = Math.Min(plaintext.Length - offset, space);
            plaintext.Slice(offset, take).CopyTo(buffer.AsSpan(filled));
            filled += take;
            offset += take;
            ProcessBuffered(buffer);
        }
    }

    private bool ConsumePreface(ReadOnlySpan<byte> input, out int consumed)
    {
        consumed = 0;
        var remaining = ClientPreface.Length - prefaceOffset;
        var available = Math.Min(remaining, input.Length);
        var expected = ClientPreface.Slice(prefaceOffset, available);
        if (!input.Slice(0, available).SequenceEqual(expected))
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return false;
        }

        prefaceOffset += available;
        consumed = available;
        if (prefaceOffset == ClientPreface.Length)
        {
            prefaceAccepted = true;
            SendServerSettings();
        }

        return true;
    }

    private void SendServerSettings()
    {
        Span<byte> frame = stackalloc byte[FrameHeaderBytes + SettingBytes];
        Http2FrameHeader.Write(frame, SettingBytes, Http2FrameType.Settings, (Http2FrameFlag)0, 0);
        var payload = frame.Slice(FrameHeaderBytes);
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)Http2SettingsId.MaxConcurrentStreams);
        BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(2), (uint)admission.MaxConcurrentStreams);
        sink.WriteControlFrame(frame);
    }

    private void ProcessBuffered(byte[] buffer)
    {
        while (filled >= FrameHeaderBytes && !failed)
        {
            var length = (buffer[0] << 16) | (buffer[1] << 8) | buffer[2];
            var type = (Http2FrameType)buffer[3];
            var flags = (Http2FrameFlag)buffer[4];
            var streamId = ((buffer[5] & 0x7f) << 24) | (buffer[6] << 16) | (buffer[7] << 8) | buffer[8];
            if (length > MaxReceiveFramePayloadBytes)
            {
                FailConnection(Http2ErrorCode.FrameSizeError);
                return;
            }

            var total = FrameHeaderBytes + length;
            if (filled < total)
                return;

            var payload = buffer.AsSpan(FrameHeaderBytes, length);
            Dispatch(type, flags, streamId, payload);
            Consume(buffer, total);
        }
    }

    private void Consume(byte[] buffer, int count)
    {
        var rest = filled - count;
        if (rest > 0)
            Buffer.BlockCopy(buffer, count, buffer, 0, rest);

        filled = rest;
    }

    private void Dispatch(Http2FrameType type, Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (collectingHeaders && type != Http2FrameType.Continuation)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        switch (type)
        {
            case Http2FrameType.Headers:
                HandleHeaders(flags, streamId, payload);
                break;
            case Http2FrameType.Continuation:
                HandleContinuation(flags, streamId, payload);
                break;
            case Http2FrameType.Data:
                HandleData(flags, streamId, payload);
                break;
            case Http2FrameType.Settings:
                HandleSettings(flags, streamId, payload);
                break;
            case Http2FrameType.Ping:
                HandlePing(flags, streamId, payload);
                break;
            case Http2FrameType.WindowUpdate:
                HandleWindowUpdate(streamId, payload);
                break;
            case Http2FrameType.RstStream:
                HandleRstStream(streamId, payload);
                break;
            case Http2FrameType.GoAway:
                HandleGoAway(streamId, payload);
                break;
            default:
                break;
        }
    }

    private void HandleHeaders(Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId == 0 || (streamId & 1) == 0)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        if ((flags & Http2FrameFlag.Padded) != 0)
        {
            if (payload.IsEmpty || payload[0] > payload.Length - 1)
            {
                FailConnection(Http2ErrorCode.ProtocolError);
                return;
            }

            payload = payload.Slice(1, payload.Length - 1 - payload[0]);
        }

        if ((flags & Http2FrameFlag.Priority) != 0)
        {
            if (payload.Length < 5)
            {
                FailConnection(Http2ErrorCode.FrameSizeError);
                return;
            }

            payload = payload.Slice(5);
        }

        if ((flags & Http2FrameFlag.EndHeaders) != 0)
        {
            ProcessHeaderBlock(streamId, flags, payload);
            return;
        }

        headerBlock = Http2WireBufferPool.Shared.Rent(BufferBytes);
        payload.CopyTo(headerBlock);
        headerBlockLength = payload.Length;
        headerBlockStreamId = streamId;
        headerBlockFlags = flags;
        collectingHeaders = true;
    }

    private void HandleContinuation(Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (!collectingHeaders || streamId != headerBlockStreamId)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        var buffer = headerBlock;
        if (buffer is null || headerBlockLength + payload.Length > BufferBytes)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        payload.CopyTo(buffer.AsSpan(headerBlockLength));
        headerBlockLength += payload.Length;
        if ((flags & Http2FrameFlag.EndHeaders) == 0)
            return;

        var blockStreamId = headerBlockStreamId;
        var blockFlags = headerBlockFlags;
        var block = buffer.AsSpan(0, headerBlockLength);
        collectingHeaders = false;
        headerBlock = null;
        headerBlockLength = 0;
        try
        {
            ProcessHeaderBlock(blockStreamId, blockFlags, block);
        }
        finally
        {
            Http2WireBufferPool.Shared.Return(buffer);
        }
    }

    private void ProcessHeaderBlock(int streamId, Http2FrameFlag flags, ReadOnlySpan<byte> block)
    {
        var endStream = (flags & Http2FrameFlag.EndStream) != 0;
        var isTrailer = inboundBodies.ContainsKey(streamId);
        using var headers = new H2H1InlineRequestHeaders(allowPseudo: !isTrailer);

        bool decoded;
        try
        {
            decoder.Decode(block, headers);
            decoded = !decoder.EndHeaderBlock();
        }
        catch (IOException)
        {
            FailConnection(Http2ErrorCode.CompressionError);
            return;
        }

        if (!decoded)
        {
            FailConnection(Http2ErrorCode.CompressionError);
            return;
        }

        if (headers.Error != null)
        {
            ResetStream(streamId, Http2ErrorCode.ProtocolError);
            return;
        }

        if (isTrailer)
        {
            HandleTrailers(streamId, endStream, headers);
            return;
        }

        HandleInitialHeaders(streamId, endStream, headers);
    }

    private void HandleInitialHeaders(int streamId, bool endStream, H2H1InlineRequestHeaders headers)
    {
        if (streamId <= lastClientStreamId)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        if (headers.Method.Length == 0)
        {
            ResetStream(streamId, Http2ErrorCode.ProtocolError);
            return;
        }

        var decision = AdmitStream(streamId, headers.Method.AsSpan());
        if (decision != H2H1InlineAdmissionDecision.Admitted)
        {
            ResetStream(streamId, Http2ErrorCode.RefusedStream);
            return;
        }

        lastClientStreamId = streamId;
        if (string.Equals(headers.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
            headRequests.Add(streamId);

        if (!IsValidRequestPseudo(headers))
        {
            ResetStream(streamId, Http2ErrorCode.ProtocolError);
            return;
        }

        if (endStream && headers.ContentLength > 0)
        {
            ResetStream(streamId, Http2ErrorCode.ProtocolError);
            return;
        }

        var chunked = !endStream && headers.ContentLength < 0;
        var originSink = originSinkFactory?.Invoke(streamId) ?? NullOriginSink;
        if (!H2H1InlineRequestHead.TryWrite(headers, chunked, originSink))
        {
            ResetStream(streamId, Http2ErrorCode.ProtocolError);
            return;
        }

        H2H1InlineRequestBody body;
        if (endStream)
            body = H2H1InlineRequestBody.OpenBodyless(streamId, originSink);
        else if (headers.ContentLength >= 0)
            body = H2H1InlineRequestBody.OpenContentLength(streamId, headers.ContentLength, originSink);
        else
            body = H2H1InlineRequestBody.OpenChunked(streamId, originSink);

        inboundBodies[streamId] = body;

        if (!endStream && headers.ExpectContinue &&
            !(body.Mode == H2H1InlineBodyMode.ContentLength && headers.ContentLength == 0))
            SendInterimContinue(streamId);
    }

    private static bool IsValidRequestPseudo(H2H1InlineRequestHeaders headers)
    {
        if (headers.Method == "CONNECT")
            return true;

        if (headers.HasProtocol)
            return false;

        if (headers.PathLength == 0)
            return false;

        if (headers.Scheme.Length == 0)
            return false;

        if (headers.AuthorityLength == 0 && !headers.SawHost)
            return false;

        return true;
    }

    private void HandleTrailers(int streamId, bool endStream, H2H1InlineRequestHeaders headers)
    {
        if (!inboundBodies.TryGetValue(streamId, out var body) ||
            !body.TryWriteTrailers(headers.Lines, endStream))
        {
            ResetStream(streamId, Http2ErrorCode.ProtocolError);
        }
    }

    private void HandleData(Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId == 0)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        var flowLength = payload.Length;
        var data = payload;
        if ((flags & Http2FrameFlag.Padded) != 0)
        {
            if (data.IsEmpty || data[0] > data.Length - 1)
            {
                FailConnection(Http2ErrorCode.ProtocolError);
                return;
            }

            data = data.Slice(1, data.Length - 1 - data[0]);
        }

        var endStream = (flags & Http2FrameFlag.EndStream) != 0;
        if (!inboundBodies.TryGetValue(streamId, out var body))
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        if (body.IsComplete)
        {
            ResetStream(streamId, Http2ErrorCode.StreamClosed);
            return;
        }

        if (!body.TryWriteData(data, endStream))
        {
            ResetStream(streamId, Http2ErrorCode.ProtocolError);
            return;
        }

        if (flowLength > 0)
        {
            EmitWindowUpdate(0, flowLength);
            EmitWindowUpdate(streamId, flowLength);
        }
    }

    private void EmitWindowUpdate(int streamId, int increment)
    {
        Span<byte> frame = stackalloc byte[FrameHeaderBytes + RstStreamPayloadBytes];
        Http2FrameHeader.Write(frame, RstStreamPayloadBytes, Http2FrameType.WindowUpdate, (Http2FrameFlag)0, streamId);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(FrameHeaderBytes), (uint)increment);
        sink.WriteControlFrame(frame);
    }

    private void SendInterimContinue(int streamId)
    {
        Span<byte> block = stackalloc byte[] { 0x08, 0x03, (byte)'1', (byte)'0', (byte)'0' };
        Span<byte> frame = stackalloc byte[FrameHeaderBytes + 5];
        Http2FrameHeader.Write(frame, block.Length, Http2FrameType.Headers, Http2FrameFlag.EndHeaders, streamId);
        block.CopyTo(frame.Slice(FrameHeaderBytes));
        sink.WriteControlFrame(frame);
    }

    private void HandleSettings(Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId != 0 || payload.Length % SettingBytes != 0)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        if ((flags & Http2FrameFlag.Ack) != 0)
        {
            if (payload.Length != 0)
            {
                FailConnection(Http2ErrorCode.FrameSizeError);
                return;
            }

            settingsAcknowledged = true;
            return;
        }

        for (var i = 0; i < payload.Length && !failed; i += SettingBytes)
        {
            var id = (Http2SettingsId)((payload[i] << 8) | payload[i + 1]);
            var value = ((uint)payload[i + 2] << 24) | ((uint)payload[i + 3] << 16)
                | ((uint)payload[i + 4] << 8) | payload[i + 5];
            ApplySetting(id, value);
        }

        if (failed)
            return;

        Span<byte> ack = stackalloc byte[FrameHeaderBytes];
        Http2FrameHeader.Write(ack, 0, Http2FrameType.Settings, Http2FrameFlag.Ack, 0);
        sink.WriteControlFrame(ack);
    }

    private void ApplySetting(Http2SettingsId id, uint value)
    {
        if (id != Http2SettingsId.InitialWindowSize)
            return;

        if (value > int.MaxValue)
        {
            FailConnection(Http2ErrorCode.FlowControlError);
            return;
        }

        if (flow.OnInitialWindowSizeChanged((int)value))
            FailConnection(Http2ErrorCode.FlowControlError);
    }

    private void HandlePing(Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId != 0 || payload.Length != PingPayloadBytes)
        {
            FailConnection(Http2ErrorCode.FrameSizeError);
            return;
        }

        if ((flags & Http2FrameFlag.Ack) != 0)
            return;

        Span<byte> frame = stackalloc byte[FrameHeaderBytes + PingPayloadBytes];
        Http2FrameHeader.Write(frame, PingPayloadBytes, Http2FrameType.Ping, Http2FrameFlag.Ack, 0);
        payload.CopyTo(frame.Slice(FrameHeaderBytes));
        sink.WriteControlFrame(frame);
    }

    private void HandleWindowUpdate(int streamId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != RstStreamPayloadBytes)
        {
            FailConnection(Http2ErrorCode.FrameSizeError);
            return;
        }

        var increment = (int)((((uint)payload[0] & 0x7f) << 24)
            | ((uint)payload[1] << 16)
            | ((uint)payload[2] << 8)
            | payload[3]);
        if (increment <= 0)
        {
            FailConnection(Http2ErrorCode.ProtocolError);
            return;
        }

        if (!flow.Grant(streamId, increment))
            return;

        if (streamId == 0)
            FailConnection(Http2ErrorCode.FlowControlError);
        else
            ResetStream(streamId, Http2ErrorCode.FlowControlError);
    }

    private void HandleRstStream(int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId == 0 || payload.Length != RstStreamPayloadBytes)
        {
            FailConnection(Http2ErrorCode.FrameSizeError);
            return;
        }

        streamTeardown?.Invoke(streamId);
        ReleaseStream(streamId);
    }

    private void HandleGoAway(int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId != 0 || payload.Length < GoAwayPayloadBytes)
        {
            FailConnection(Http2ErrorCode.FrameSizeError);
            return;
        }

        var lastStreamId = ((payload[0] & 0x7f) << 24) | (payload[1] << 16) | (payload[2] << 8) | payload[3];
        var errorCode = (Http2ErrorCode)(((uint)payload[4] << 24) | ((uint)payload[5] << 16)
            | ((uint)payload[6] << 8) | payload[7]);
        draining = true;
        if (goAwayLastStreamId < 0 || lastStreamId < goAwayLastStreamId)
            goAwayLastStreamId = lastStreamId;
        goAwayErrorCode = errorCode;
    }

    private void ResetStream(int streamId, Http2ErrorCode errorCode)
    {
        streamTeardown?.Invoke(streamId);
        ReleaseStream(streamId);
        Span<byte> frame = stackalloc byte[FrameHeaderBytes + RstStreamPayloadBytes];
        Http2FrameHeader.Write(frame, RstStreamPayloadBytes, Http2FrameType.RstStream, (Http2FrameFlag)0, streamId);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(FrameHeaderBytes), (uint)errorCode);
        sink.WriteControlFrame(frame);
    }

    private void FailConnection(Http2ErrorCode errorCode)
    {
        if (failed)
            return;

        failed = true;
        failureError = errorCode;
        Span<byte> frame = stackalloc byte[FrameHeaderBytes + GoAwayPayloadBytes];
        Http2FrameHeader.Write(frame, GoAwayPayloadBytes, Http2FrameType.GoAway, (Http2FrameFlag)0, 0);
        var payload = frame.Slice(FrameHeaderBytes);
        BinaryPrimitives.WriteUInt32BigEndian(payload, 0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(4), (uint)errorCode);
        sink.WriteControlFrame(frame);
    }

    public void Dispose()
    {
        var buffer = receive;
        receive = null;
        if (buffer is not null)
            Http2WireBufferPool.Shared.Return(buffer);
        var pendingHeaders = headerBlock;
        headerBlock = null;
        collectingHeaders = false;
        if (pendingHeaders is not null)
            Http2WireBufferPool.Shared.Return(pendingHeaders);
        inboundBodies.Clear();
    }
}
