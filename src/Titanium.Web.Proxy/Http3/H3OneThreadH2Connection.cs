using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Models;
using HpackDecoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using StaticTable = Titanium.Web.Proxy.Http2.Hpack.StaticTable;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Receiver of one origin HTTP/2 response stream. Calls run on the owning loop thread only.
/// </summary>
internal interface IH3OneThreadH2StreamSink
{
    void OnHeaders(int streamId, byte[] qpack, int length, int statusCode, bool endStream);

    void OnData(int streamId, ReadOnlySpan<byte> payload, bool endStream);

    void OnReset(int streamId, long errorCode);

    bool IsWriteBlocked => false;
}

/// <summary>
///     Single-threaded HTTP/2 origin connection owned by one one-thread loop. It holds no locks and
///     never hops threads: the caller feeds decrypted plaintext in and drains encoded frames out.
///     Every buffer is at most 65,536 bytes, so nothing lands on the large object heap.
/// </summary>
internal sealed class H3OneThreadH2Connection : IDisposable
{
    internal const int BufferBytes = 65_536;
    internal const int AdvertisedMaxFrameSize = 16_384;
    internal const int AdvertisedMaxConcurrentStreams = 128;
    internal const long DefaultInitialWindowSize = 65_535;
    private const int MaxWindowSize = int.MaxValue;

    private const long ErrorNoError = 0;
    private const long ErrorProtocol = 1;
    private const long ErrorFlowControl = 3;
    private const long ErrorFrameSize = 6;
    private const long ErrorRefusedStream = 7;
    internal const long ErrorInternal = 2;
    internal const long ErrorCancel = 8;

    internal static ReadOnlySpan<byte> ClientPreface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

    private readonly Dictionary<int, StreamState> _streams = new();
    private readonly List<byte[]> _output = new();
    private readonly HpackEncoder _encoder = new(4096);
    private readonly HpackDecoder _decoder;
    private readonly MemoryStream _encodeStream = new();
    private readonly BinaryWriter _encodeWriter;
    private readonly H3H2QpackCapture _discardCapture = new();
    private byte[]? _recv = ArrayPool<byte>.Shared.Rent(BufferBytes);
    private byte[]? _headerBlock = ArrayPool<byte>.Shared.Rent(BufferBytes);
    private int _filled;
    private int _nextStreamId = 1;
    private int _pendingHeaderStreamId;
    private int _pendingHeaderLength;
    private bool _pendingHeaderEndStream;
    private bool _closed;
    private bool _disposed;

    internal H3OneThreadH2Connection(int maxDecodedHeaderListBytes = BufferBytes)
    {
        _decoder = new HpackDecoder(maxDecodedHeaderListBytes, 4096);
        _encodeWriter = new BinaryWriter(_encodeStream, System.Text.Encoding.ASCII, leaveOpen: true);
    }

    internal int ActiveStreams => _streams.Count;

    internal int MaxConcurrentStreams { get; private set; } = AdvertisedMaxConcurrentStreams;

    internal long PeerInitialWindowSize { get; private set; } = DefaultInitialWindowSize;

    internal long PeerMaxFrameSize { get; private set; } = AdvertisedMaxFrameSize;

    internal long ConnectionSendWindow { get; private set; } = DefaultInitialWindowSize;

    internal bool IsDraining { get; private set; }

    internal int GoAwayLastStreamId { get; private set; } = -1;

    internal bool IsClosed => _closed || (IsDraining && _streams.Count == 0);

    internal bool HasOutput => _output.Count > 0;

    internal long StreamSendWindow(int streamId) =>
        _streams.TryGetValue(streamId, out var state) ? state.SendWindow : 0;

    internal bool AnyStreamWriteBlocked()
    {
        foreach (var state in _streams.Values)
        {
            if (state.Sink.IsWriteBlocked)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Cancels one origin stream and queues the RST_STREAM frame for the peer.</summary>
    internal bool TryCancelStream(int streamId, long errorCode)
    {
        ThrowIfDisposed();
        if (!_streams.Remove(streamId, out var state))
        {
            return false;
        }

        state.Capture.Abandon();
        Span<byte> payload = stackalloc byte[4];
        payload[0] = (byte)((errorCode >> 24) & 0x7f);
        payload[1] = (byte)((errorCode >> 16) & 0xff);
        payload[2] = (byte)((errorCode >> 8) & 0xff);
        payload[3] = (byte)(errorCode & 0xff);
        QueueControl(Http2FrameType.RstStream, 0, streamId, payload);
        return true;
    }

    /// <summary>Fails every active stream and queues GOAWAY after a transport or protocol failure.</summary>
    internal void Abort(long errorCode)
    {
        if (_disposed)
        {
            return;
        }

        FailConnection(errorCode);
    }

    /// <summary>Queues the client preface and the connection SETTINGS frame.</summary>
    internal void Start()
    {
        ThrowIfDisposed();
        if (IsClosed)
        {
            return;
        }

        var preface = ClientPreface.ToArray();
        _output.Add(preface);
        var settings = new byte[9 + 6];
        WriteFrameHeader(settings, 6, Http2FrameType.Settings, 0, 0);
        WriteSetting(settings.AsSpan(9), SettingsEnablePush, 0);
        _output.Add(settings);
    }

    internal byte[] TakeOutput()
    {
        if (_output.Count == 0)
        {
            return [];
        }

        if (_output.Count == 1)
        {
            var only = _output[0];
            _output.Clear();
            return only;
        }

        var total = 0;
        for (var i = 0; i < _output.Count; i++)
        {
            total += _output[i].Length;
        }

        var result = new byte[total];
        var offset = 0;
        for (var i = 0; i < _output.Count; i++)
        {
            var chunk = _output[i];
            chunk.CopyTo(result, offset);
            offset += chunk.Length;
        }

        _output.Clear();
        return result;
    }

    /// <summary>
    ///     Encodes one bodiless request as a HEADERS frame with END_HEADERS | END_STREAM and opens
    ///     its stream. Returns false when the connection is draining, closed, or at its stream limit.
    /// </summary>
    internal bool TryOpenStream(
        string method,
        string scheme,
        string authority,
        string path,
        IReadOnlyList<(string Name, string Value)> headers,
        IH3OneThreadH2StreamSink sink,
        out int streamId)
    {
        ThrowIfDisposed();
        streamId = 0;
        if (IsClosed || IsDraining || _streams.Count >= MaxConcurrentStreams || sink == null)
        {
            return false;
        }

        var id = _nextStreamId;
        _nextStreamId = checked(_nextStreamId + 2);
        var block = EncodeRequestHeaders(method, scheme, authority, path, headers);
        var frame = new byte[9 + block.Length];
        WriteFrameHeader(frame, block.Length, Http2FrameType.Headers,
            (byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream), id);
        block.CopyTo(frame, 9);
        _output.Add(frame);
        _streams.Add(id, new StreamState(sink, PeerInitialWindowSize));
        streamId = id;
        return true;
    }

    /// <summary>Feeds decrypted origin bytes and parses every complete frame they contain.</summary>
    internal void OnPlaintext(ReadOnlySpan<byte> plaintext)
    {
        ThrowIfDisposed();
        if (_closed || plaintext.IsEmpty)
        {
            return;
        }

        if (_recv == null)
        {
            return;
        }

        var offset = 0;
        while (offset < plaintext.Length && !_closed)
        {
            var direct = Math.Min(plaintext.Length - offset, _recv.Length - _filled);
            if (direct <= 0)
            {
                FailConnection(ErrorFlowControl);
                return;
            }

            plaintext.Slice(offset, direct).CopyTo(_recv.AsSpan(_filled));
            _filled += direct;
            offset += direct;
            ProcessBuffered();
        }
    }

    private void ProcessBuffered()
    {
        while (_filled >= 9 && !_closed && _recv != null)
        {
            var length = (_recv[0] << 16) | (_recv[1] << 8) | _recv[2];
            var type = (Http2FrameType)_recv[3];
            var flags = _recv[4];
            var streamId = ((_recv[5] & 0x7f) << 24) | (_recv[6] << 16) | (_recv[7] << 8) | _recv[8];
            if ((uint)length > (uint)AdvertisedMaxFrameSize)
            {
                FailConnection(ErrorFrameSize);
                return;
            }

            var total = 9 + length;
            if (_filled < total)
            {
                return;
            }

            var frame = _recv.AsSpan(9, length);
            Dispatch(type, flags, streamId, frame);
            Consume(total);
        }
    }

    private void Consume(int count)
    {
        if (_recv == null)
        {
            return;
        }

        var rest = _filled - count;
        if (rest > 0)
        {
            Buffer.BlockCopy(_recv, count, _recv, 0, rest);
        }

        _filled = rest;
    }

    private void Dispatch(Http2FrameType type, byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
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
            case Http2FrameType.Headers:
                HandleHeaders(flags, streamId, payload);
                break;
            case Http2FrameType.Continuation:
                HandleContinuation(flags, streamId, payload);
                break;
            case Http2FrameType.Data:
                HandleData(flags, streamId, payload);
                break;
            case Http2FrameType.Priority:
                if (streamId == 0 || payload.Length != 5)
                {
                    FailConnection(ErrorFrameSize);
                }

                break;
            case Http2FrameType.PushPromise:
                FailConnection(ErrorProtocol);
                break;
            default:
                break;
        }
    }

    private void HandleSettings(byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId != 0 || payload.Length % 6 != 0)
        {
            FailConnection(ErrorProtocol);
            return;
        }

        if ((flags & (byte)Http2FrameFlag.Ack) != 0)
        {
            return;
        }

        for (var i = 0; i < payload.Length; i += 6)
        {
            var id = (payload[i] << 8) | payload[i + 1];
            var value = ((long)payload[i + 2] << 24) | ((long)payload[i + 3] << 16)
                | ((long)payload[i + 4] << 8) | payload[i + 5];
            ApplySetting(id, value);
            if (_closed)
            {
                return;
            }
        }

        QueueControl(Http2FrameType.Settings, (byte)Http2FrameFlag.Ack, 0, ReadOnlySpan<byte>.Empty);
    }

    private void ApplySetting(int id, long value)
    {
        switch (id)
        {
            case SettingsHeaderTableSize:
            case SettingsEnablePush:
            case SettingsMaxHeaderListSize:
                break;
            case SettingsMaxConcurrentStreams:
                MaxConcurrentStreams = (int)Math.Min(value, int.MaxValue);
                break;
            case SettingsInitialWindowSize:
                if (value > MaxWindowSize)
                {
                    FailConnection(ErrorFlowControl);
                    return;
                }

                var delta = value - PeerInitialWindowSize;
                PeerInitialWindowSize = value;
                foreach (var state in _streams.Values)
                {
                    state.SendWindow = ClampWindow(state.SendWindow + delta);
                }

                break;
            case SettingsMaxFrameSize:
                if (value < AdvertisedMaxFrameSize || value > 16_777_215)
                {
                    FailConnection(ErrorProtocol);
                    return;
                }

                PeerMaxFrameSize = value;
                break;
        }
    }

    private void HandlePing(byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId != 0 || payload.Length != 8)
        {
            FailConnection(ErrorFrameSize);
            return;
        }

        if ((flags & (byte)Http2FrameFlag.Ack) != 0)
        {
            return;
        }

        QueueControl(Http2FrameType.Ping, (byte)Http2FrameFlag.Ack, 0, payload);
    }

    private void HandleWindowUpdate(int streamId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4)
        {
            FailConnection(ErrorFrameSize);
            return;
        }

        var increment = ((payload[0] & 0x7f) << 24) | (payload[1] << 16) | (payload[2] << 8) | payload[3];
        if (increment == 0)
        {
            FailConnection(ErrorProtocol);
            return;
        }

        if (streamId == 0)
        {
            ConnectionSendWindow += increment;
            if (ConnectionSendWindow > MaxWindowSize)
            {
                FailConnection(ErrorFlowControl);
            }

            return;
        }

        if (!_streams.TryGetValue(streamId, out var state))
        {
            return;
        }

        state.SendWindow += increment;
        if (state.SendWindow > MaxWindowSize)
        {
            RemoveStream(streamId, ErrorFlowControl);
        }
    }

    private void HandleRstStream(int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId == 0 || payload.Length != 4)
        {
            FailConnection(ErrorFrameSize);
            return;
        }

        var errorCode = ((long)payload[0] << 24) | ((long)payload[1] << 16)
            | ((long)payload[2] << 8) | payload[3];
        RemoveStream(streamId, errorCode);
    }

    private void HandleGoAway(int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId != 0 || payload.Length < 8)
        {
            FailConnection(ErrorFrameSize);
            return;
        }

        var lastStreamId = ((payload[0] & 0x7f) << 24) | (payload[1] << 16) | (payload[2] << 8) | payload[3];
        var errorCode = ((long)payload[4] << 24) | ((long)payload[5] << 16)
            | ((long)payload[6] << 8) | payload[7];
        IsDraining = true;
        if (GoAwayLastStreamId < 0 || lastStreamId < GoAwayLastStreamId)
        {
            GoAwayLastStreamId = lastStreamId;
        }

        if (errorCode != ErrorNoError)
        {
            _closed = true;
            GoAwayLastStreamId = 0;
        }

        List<int>? aborted = null;
        foreach (var id in _streams.Keys)
        {
            if (errorCode != ErrorNoError || id > GoAwayLastStreamId)
            {
                (aborted ??= new List<int>()).Add(id);
            }
        }

        if (aborted != null)
        {
            foreach (var id in aborted)
            {
                RemoveStream(id, errorCode);
            }
        }

        if (_streams.Count == 0)
        {
            _closed = true;
        }
    }

    private void HandleHeaders(byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId == 0 || (streamId & 1) == 0 || _pendingHeaderStreamId != 0)
        {
            FailConnection(ErrorProtocol);
            return;
        }

        var offset = 0;
        var padding = 0;
        if ((flags & (byte)Http2FrameFlag.Padded) != 0)
        {
            if (payload.IsEmpty)
            {
                FailConnection(ErrorProtocol);
                return;
            }

            padding = payload[0];
            offset = 1;
        }

        if ((flags & (byte)Http2FrameFlag.Priority) != 0)
        {
            offset += 5;
        }

        if (padding > payload.Length - offset || offset > payload.Length)
        {
            FailConnection(ErrorProtocol);
            return;
        }

        var fragment = payload.Slice(offset, payload.Length - offset - padding);
        StartHeaderBlock(streamId, (flags & (byte)Http2FrameFlag.EndStream) != 0, fragment);
        if (_closed)
        {
            return;
        }

        if ((flags & (byte)Http2FrameFlag.EndHeaders) != 0)
        {
            CompleteHeaderBlock();
        }
    }

    private void HandleContinuation(byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (_pendingHeaderStreamId == 0 || streamId != _pendingHeaderStreamId)
        {
            FailConnection(ErrorProtocol);
            return;
        }

        if (!AppendHeaderBlock(payload))
        {
            FailConnection(ErrorFrameSize);
            return;
        }

        if ((flags & (byte)Http2FrameFlag.EndHeaders) != 0)
        {
            CompleteHeaderBlock();
        }
    }

    private void StartHeaderBlock(int streamId, bool endStream, ReadOnlySpan<byte> fragment)
    {
        _pendingHeaderStreamId = streamId;
        _pendingHeaderEndStream = endStream;
        _pendingHeaderLength = 0;
        if (!AppendHeaderBlock(fragment))
        {
            FailConnection(ErrorFrameSize);
        }
    }

    private bool AppendHeaderBlock(ReadOnlySpan<byte> fragment)
    {
        if (_headerBlock == null || _pendingHeaderLength + fragment.Length > _headerBlock.Length)
        {
            return false;
        }

        fragment.CopyTo(_headerBlock.AsSpan(_pendingHeaderLength));
        _pendingHeaderLength += fragment.Length;
        return true;
    }

    private void CompleteHeaderBlock()
    {
        var streamId = _pendingHeaderStreamId;
        var endStream = _pendingHeaderEndStream;
        var block = _headerBlock.AsSpan(0, _pendingHeaderLength);
        _pendingHeaderStreamId = 0;
        _pendingHeaderEndStream = false;
        _pendingHeaderLength = 0;

        // The HPACK dynamic table is connection-scoped, so even an unknown stream's block has to
        // be decoded before it can be discarded.
        var capture = _streams.TryGetValue(streamId, out var state)
            ? state.Capture
            : _discardCapture;
        try
        {
            capture.Begin(default);
            _decoder.Decode(block, capture);
            if (_decoder.EndHeaderBlock())
            {
                capture.Abandon();
                FailConnection(ErrorProtocol);
                return;
            }

            capture.Finish();
        }
        catch (Exception)
        {
            capture.Abandon();
            FailConnection(ErrorProtocol);
            return;
        }

        if (!_streams.TryGetValue(streamId, out state))
        {
            _discardCapture.Abandon();
            return;
        }

        var qpack = capture.Block ?? [];
        try
        {
            state.Sink.OnHeaders(streamId, qpack, qpack.Length, capture.StatusCode, endStream);
        }
        catch (Exception)
        {
            RemoveStream(streamId, ErrorProtocol);
            return;
        }

        if (endStream)
        {
            RemoveStream(streamId, ErrorNoError, notifyReset: false);
        }
    }

    private void HandleData(byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        if (streamId == 0)
        {
            FailConnection(ErrorProtocol);
            return;
        }

        var offset = 0;
        var padding = 0;
        if ((flags & (byte)Http2FrameFlag.Padded) != 0)
        {
            if (payload.IsEmpty)
            {
                FailConnection(ErrorProtocol);
                return;
            }

            padding = payload[0];
            offset = 1;
        }

        if (padding > payload.Length - offset || offset > payload.Length)
        {
            FailConnection(ErrorProtocol);
            return;
        }

        var data = payload.Slice(offset, payload.Length - offset - padding);
        var consumed = payload.Length;
        if (consumed > 0)
        {
            QueueWindowUpdate(0, consumed);
            QueueWindowUpdate(streamId, consumed);
        }

        if (!_streams.TryGetValue(streamId, out var state))
        {
            return;
        }

        var endStream = (flags & (byte)Http2FrameFlag.EndStream) != 0;
        try
        {
            state.Sink.OnData(streamId, data, endStream);
        }
        catch (Exception)
        {
            RemoveStream(streamId, ErrorProtocol);
            return;
        }

        if (endStream)
        {
            RemoveStream(streamId, ErrorNoError, notifyReset: false);
        }
    }

    private void QueueWindowUpdate(int streamId, int increment)
    {
        if (increment <= 0)
        {
            return;
        }

        Span<byte> payload = stackalloc byte[4];
        payload[0] = (byte)((increment >> 24) & 0x7f);
        payload[1] = (byte)((increment >> 16) & 0xff);
        payload[2] = (byte)((increment >> 8) & 0xff);
        payload[3] = (byte)(increment & 0xff);
        QueueControl(Http2FrameType.WindowUpdate, 0, streamId, payload);
    }

    private void QueueControl(Http2FrameType type, byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];
        WriteFrameHeader(frame, payload.Length, type, flags, streamId);
        payload.CopyTo(frame.AsSpan(9));
        _output.Add(frame);
    }

    private void RemoveStream(int streamId, long errorCode, bool notifyReset = true)
    {
        if (!_streams.Remove(streamId, out var state))
        {
            return;
        }

        state.Capture.Abandon();
        if (notifyReset)
        {
            try
            {
                state.Sink.OnReset(streamId, errorCode);
            }
            catch (Exception)
            {
            }
        }
    }

    private void FailConnection(long errorCode)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _pendingHeaderStreamId = 0;
        _pendingHeaderLength = 0;
        Span<byte> payload = stackalloc byte[8];
        payload[4] = (byte)((errorCode >> 24) & 0xff);
        payload[5] = (byte)((errorCode >> 16) & 0xff);
        payload[6] = (byte)((errorCode >> 8) & 0xff);
        payload[7] = (byte)(errorCode & 0xff);
        QueueControl(Http2FrameType.GoAway, 0, 0, payload);
        var ids = new List<int>(_streams.Keys);
        foreach (var id in ids)
        {
            RemoveStream(id, errorCode);
        }
    }

    private byte[] EncodeRequestHeaders(
        string method,
        string scheme,
        string authority,
        string path,
        IReadOnlyList<(string Name, string Value)> headers)
    {
        _encodeStream.SetLength(0);
        _encoder.EncodeHeader(_encodeWriter, StaticTable.KnownHeaderMethod, (ByteString)method);
        _encoder.EncodeHeader(_encodeWriter, StaticTable.KnownHeaderAuhtority, (ByteString)authority);
        _encoder.EncodeHeader(_encodeWriter, StaticTable.KnownHeaderScheme, (ByteString)scheme);
        _encoder.EncodeHeader(_encodeWriter, StaticTable.KnownHeaderPath, (ByteString)path);
        for (var i = 0; i < headers.Count; i++)
        {
            var (name, value) = headers[i];
            if (string.IsNullOrEmpty(name) || name[0] == ':' || IsSkippedRequestHeader(name))
            {
                continue;
            }

            _encoder.EncodeHeader(_encodeWriter, (ByteString)name, (ByteString)value);
        }

        _encodeWriter.Flush();
        var length = (int)_encodeStream.Length;
        var block = new byte[length];
        _encodeStream.GetBuffer().AsSpan(0, length).CopyTo(block);
        return block;
    }

    private static bool IsSkippedRequestHeader(string name) =>
        name.Equals("host", StringComparison.OrdinalIgnoreCase)
        || name.Equals("connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("keep-alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("proxy-connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("proxy-authenticate", StringComparison.OrdinalIgnoreCase)
        || name.Equals("proxy-authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("te", StringComparison.OrdinalIgnoreCase);

    private static long ClampWindow(long value)
    {
        if (value > MaxWindowSize)
        {
            return MaxWindowSize;
        }

        return value < 0 ? 0 : value;
    }

    internal static void WriteFrameHeader(
        Span<byte> destination, int length, Http2FrameType type, byte flags, int streamId)
    {
        destination[0] = (byte)((length >> 16) & 0xff);
        destination[1] = (byte)((length >> 8) & 0xff);
        destination[2] = (byte)(length & 0xff);
        destination[3] = (byte)type;
        destination[4] = flags;
        destination[5] = (byte)((streamId >> 24) & 0x7f);
        destination[6] = (byte)((streamId >> 16) & 0xff);
        destination[7] = (byte)((streamId >> 8) & 0xff);
        destination[8] = (byte)(streamId & 0xff);
    }

    private static void WriteSetting(Span<byte> destination, int id, long value)
    {
        destination[0] = (byte)((id >> 8) & 0xff);
        destination[1] = (byte)(id & 0xff);
        destination[2] = (byte)((value >> 24) & 0xff);
        destination[3] = (byte)((value >> 16) & 0xff);
        destination[4] = (byte)((value >> 8) & 0xff);
        destination[5] = (byte)(value & 0xff);
    }

    private const int SettingsHeaderTableSize = 1;
    private const int SettingsEnablePush = 2;
    private const int SettingsMaxConcurrentStreams = 3;
    private const int SettingsInitialWindowSize = 4;
    private const int SettingsMaxFrameSize = 5;
    private const int SettingsMaxHeaderListSize = 6;

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(H3OneThreadH2Connection));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _closed = true;
        foreach (var state in _streams.Values)
        {
            state.Capture.Abandon();
        }

        _streams.Clear();
        _output.Clear();
        _encodeWriter.Dispose();
        _encodeStream.Dispose();
        if (_recv != null)
        {
            ArrayPool<byte>.Shared.Return(_recv);
            _recv = null;
        }

        if (_headerBlock != null)
        {
            ArrayPool<byte>.Shared.Return(_headerBlock);
            _headerBlock = null;
        }
    }

    private sealed class StreamState
    {
        internal StreamState(IH3OneThreadH2StreamSink sink, long sendWindow)
        {
            Sink = sink;
            SendWindow = sendWindow;
            Capture = new H3H2QpackCapture();
        }

        internal IH3OneThreadH2StreamSink Sink { get; }

        internal long SendWindow { get; set; }

        internal H3H2QpackCapture Capture { get; }
    }
}
