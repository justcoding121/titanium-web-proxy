using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Titanium.Quic.UdpOffload;

namespace Titanium.Web.Proxy.Network;

/// <summary>Why an inline connection was returned to the session path.</summary>
internal enum H1InlineHandoffReason : byte
{
    None = 0,
    NotSimple = 1,
    ChunkedRequest = 2,
    Upgrade = 3,
    ExpectContinue = 4,
    BodyTooLarge = 5,
    CloseRequested = 6,
    ProtocolError = 7,
    RequiresRewrite = 8,
    SplitHead = 9,
}

/// <summary>How the byte count of the current response body is delimited.</summary>
internal enum H1InlineBodyMode : byte
{
    None = 0,
    ContentLength = 1,
    Chunked = 2,
    UntilClose = 3,
}

/// <summary>
///     One client/origin descriptor pair owned by an inline reactor shard.
///     <para>
///         Eligibility is decided with <c>MSG_PEEK</c>, so a connection that is not a simple keep-alive exchange is
///         returned to the session path with <em>zero</em> bytes consumed. That makes the handoff lossless by
///         construction and needs no injection seam on the session stream type.
///     </para>
///     <para>
///         Both descriptors live on the same shard, so a relayed exchange runs on one thread with no locks. Head and
///         any already-buffered body leave in a single <c>send</c>; a body larger than the buffer streams in
///         <see cref="ReadBufferBytes" /> chunks with <c>EPOLLOUT</c> resume.
///     </para>
/// </summary>
internal sealed class H1InlineConnection
{
    internal const int ReadBufferBytes = 65536;

    private const int MsgPeek = 2;

    private const uint InMask = LinuxEpollNative.EpollIn;
    private const uint OutMask = LinuxEpollNative.EpollOut;
    private const uint RdHupMask = LinuxEpollNative.EpollRdHup;
    private const uint ErrMask = LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup;

    private readonly H1InlineReactor.Shard _shard;
    private readonly H1InlineReactor _reactor;
    private readonly H1InlineEndpoint _endPoint;

    private readonly byte[] _clientRead = GC.AllocateUninitializedArray<byte>(ReadBufferBytes);
    private readonly byte[] _originRead = GC.AllocateUninitializedArray<byte>(ReadBufferBytes);

    /// <summary>
    ///     Staging buffer for bytes queued to the client. Separate from <see cref="_originRead" /> because the
    ///     response bytes are read *from* that buffer; staging into it would overlap the very range being copied.
    /// </summary>
    private readonly byte[] _clientWrite = GC.AllocateUninitializedArray<byte>(ReadBufferBytes);

    private int _client;
    private int _origin;
    private int _toOriginLength;
    private int _toOriginOffset;
    private int _toClientLength;
    private int _toClientOffset;
    private bool _clientCloseAfter;
    private bool _requestPending;
    private int _released;

    // Response framing progress.
    private H1InlineBodyMode _bodyMode;
    private long _bodyRemaining;
    private ChunkPhase _chunkPhase;
    private long _chunkRemaining;
    private int _trailerIndex;
    private bool _awaitingInterimHead;

    /// <summary>
    ///     Trailer section progress, tracking whether the current line is empty.
    ///     <c>0</c> at the start of a line, <c>1</c> mid-line with content, <c>2</c> after a CR that closed a
    ///     non-empty line, <c>3</c> after a CR at the start of a line. The section ends only on the LF that closes
    ///     an <em>empty</em> line, which is state <c>3</c>.
    /// </summary>
    private int TrailerIndex
    {
        get => _trailerIndex;
        set => _trailerIndex = value;
    }

    private const int TrailerComplete = 4;

    private static int AdvanceTrailer(int state, byte b)
    {
        return state switch
        {
            // Start of a line: a CR may be opening the terminating empty line, anything else is trailer content.
            0 when b == (byte)'\r' => 3,
            0 => 1,
            // Mid-line: a CR may end this trailer line.
            1 when b == (byte)'\r' => 2,
            1 => 1,
            // A non-empty trailer line closed; the next byte begins a new line.
            2 when b == (byte)'\n' => 0,
            2 => 1,
            // An empty line closed: this LF terminates the trailer section.
            3 when b == (byte)'\n' => TrailerComplete,
            3 => 3,
            _ => 0,
        };
    }

    private enum ChunkPhase : byte
    {
        SizeLine = 0,
        SizeLineLf = 1,
        Data = 2,
        DataCr = 3,
        DataLf = 4,
        Trailer = 5,
        Done = 6,
    }

    internal H1InlineConnection(H1InlineReactor.Shard shard, H1InlineReactor reactor, int client, int origin)
    {
        _shard = shard;
        _reactor = reactor;
        _endPoint = reactor.EndPoint;
        _client = client;
        _origin = origin;
    }

    internal int Client => _client;

    internal int Origin => _origin;

    internal bool Register() =>
        _shard.Register(_client, InMask | RdHupMask) && _shard.Register(_origin, InMask | RdHupMask);

    internal void Close()
    {
        if (_client >= 0)
        {
            LinuxEpollNative.Close(_client);
            _client = -1;
        }

        if (_origin >= 0)
        {
            LinuxEpollNative.Close(_origin);
            _origin = -1;
        }

        // Admission is released exactly once: a connection can be closed by its own path and again by the shard's
        // shutdown sweep, and a second release would decrement the server counters twice.
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _reactor.Server.ReleaseInlineClient(_endPoint.EndPoint);
        }
    }

    internal void OnEvent(int descriptor, uint mask)
    {
        if ((mask & ErrMask) != 0 && (mask & InMask) == 0)
        {
            Drop();
            return;
        }

        if (descriptor == _origin)
        {
            if ((mask & OutMask) != 0 && _toOriginLength > _toOriginOffset)
            {
                FlushToOrigin();
            }

            if (_origin >= 0 && (mask & InMask) != 0 && _requestPending
                && _toOriginLength <= _toOriginOffset)
            {
                ReadOrigin();
            }

            if (_origin >= 0)
            {
                UpdateInterest();
            }

            return;
        }

        if ((mask & OutMask) != 0 && _toClientLength > _toClientOffset)
        {
            FlushToClient();
            if (_client >= 0 && _toClientLength <= _toClientOffset && _clientCloseAfter)
            {
                Drop();
                return;
            }
        }

        if (_client >= 0 && (mask & InMask) != 0 && !_requestPending
            && _toClientLength <= _toClientOffset)
        {
            ReadClient();
        }

        if (_client >= 0)
        {
            UpdateInterest();
        }
    }

    /// <summary>
    ///     Recomputes both descriptors' epoll interest from the current state. Level-triggered epoll re-reports a
    ///     ready descriptor every wait, so each side is enabled only while it can make progress: the client is
    ///     readable only between exchanges, the origin only while a request is outstanding, and EPOLLOUT is armed
    ///     only while bytes are actually queued. That is what keeps the loop from busy-spinning.
    /// </summary>
    private void UpdateInterest()
    {
        if (_client < 0 || _origin < 0)
        {
            return;
        }

        var clientMask = RdHupMask;
        if (_toClientLength > _toClientOffset)
        {
            clientMask |= OutMask;
        }
        else if (!_requestPending)
        {
            clientMask |= InMask;
        }

        var originMask = RdHupMask;
        if (_toOriginLength > _toOriginOffset)
        {
            originMask |= OutMask;
        }
        else if (_requestPending)
        {
            originMask |= InMask;
        }

        if (!_shard.Modify(_client, clientMask) || !_shard.Modify(_origin, originMask))
        {
            Drop();
        }
    }

    private void Drop()
    {
        _shard.Detach(this);
        Close();
    }

    // ---- client -> origin -------------------------------------------------

    private unsafe void ReadClient()
    {
        // One request in flight per connection: a pipelined second request waits for this response.
        if (_requestPending)
        {
            return;
        }

        int peeked;
        fixed (byte* buffer = _clientRead)
        {
            peeked = (int)LinuxEpollNative.Recv(_client, buffer, (nuint)ReadBufferBytes,
                LinuxEpollNative.MsgDontWait | MsgPeek);
        }

        if (peeked == 0)
        {
            Drop();
            return;
        }

        if (peeked < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr)
            {
                return;
            }

            Drop();
            return;
        }

        var head = H1FlatWireRelay.TryScanRequestHead(_clientRead.AsSpan(0, peeked));
        if (head.Kind == H1FlatHeadKind.Fallback)
        {
            HandOff(H1InlineHandoffReason.ProtocolError);
            return;
        }

        if (head.Kind == H1FlatHeadKind.NeedMore)
        {
            // A head still arriving is ordinary; the next edge peeks again. Only a head that fills the whole
            // buffer without a terminator can never fit here.
            if (peeked >= ReadBufferBytes)
            {
                HandOff(H1InlineHandoffReason.SplitHead);
            }

            return;
        }

        if (head.IsChunked)
        {
            HandOff(H1InlineHandoffReason.ChunkedRequest);
            return;
        }

        if (head.ContentLength > H1FlatWireRelay.MaxFlatBodyBytes)
        {
            HandOff(H1InlineHandoffReason.BodyTooLarge);
            return;
        }

        if (_reactor.Server.InlineHeaderCountExceeded(head.HeaderCount))
        {
            HandOff(H1InlineHandoffReason.ProtocolError);
            return;
        }

        // Exactly one rewrite implementation decides whether the head can leave verbatim. With no Connection
        // header on an HTTP/1.1 request this is all-false, which is the shape the reverse-proxy workloads send.
        var rewrite = H1FlatWireRelay.BaseRewrite(_reactor.Server, head, H1FlatModeKind.Transparent);
        if (rewrite.StripConnection || rewrite.StripHopByHop || rewrite.ForceHttp11 || rewrite.AddKeepAlive)
        {
            HandOff(H1InlineHandoffReason.RequiresRewrite);
            return;
        }

        var bodyLength = head.ContentLength < 0 ? 0 : (int)head.ContentLength;
        var total = head.HeadLength + bodyLength;
        if (total > peeked)
        {
            // The body is still arriving. Park; the next edge peeks the whole request.
            return;
        }

        // Consume exactly the request now, so head and body leave in one send.
        int read;
        fixed (byte* buffer = _clientRead)
        {
            read = (int)LinuxEpollNative.Recv(_client, buffer, (nuint)total, LinuxEpollNative.MsgDontWait);
        }

        if (read != total)
        {
            // The peer changed state between peek and read. Nothing has been relayed, so return it untouched.
            HandOff(H1InlineHandoffReason.NotSimple);
            return;
        }

        _clientCloseAfter = head.CloseAfter;
        _requestPending = true;
        _toOriginLength = total;
        _toOriginOffset = 0;
        FlushToOrigin();
        UpdateInterest();
    }

    // ---- origin -> client -------------------------------------------------

    private unsafe void ReadOrigin()
    {
        int read;
        fixed (byte* buffer = _originRead)
        {
            read = (int)LinuxEpollNative.Recv(_origin, buffer, (nuint)ReadBufferBytes, LinuxEpollNative.MsgDontWait);
        }

        if (read == 0)
        {
            // A close-delimited body ends here; everything buffered has already been forwarded.
            Drop();
            return;
        }

        if (read < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr)
            {
                return;
            }

            Drop();
            return;
        }

        if (_awaitingInterimHead || _bodyMode == H1InlineBodyMode.None)
        {
            var head = H1FlatWireRelay.TryScanResponseHead(_originRead.AsSpan(0, read));
            if (head.Kind == H1FlatHeadKind.NeedMore)
            {
                // Head split across reads, or larger than the buffer. The request is already spent, so this pair
                // cannot go back; fail it rather than mis-frame the client.
                Fail();
                return;
            }

            if (head.Kind == H1FlatHeadKind.Fallback)
            {
                Fail();
                return;
            }

            if (head.IsInterim && head.StatusCode != 101)
            {
                // Forward the interim head and keep scanning for the final one.
                Forward(_originRead, 0, head.HeadLength);
                _awaitingInterimHead = true;
                return;
            }

            if (head.IsInterim)
            {
                // 101 Switching Protocols is an upgrade; the session path owns it.
                Fail();
                return;
            }

            _awaitingInterimHead = false;
            _bodyMode = head.IsChunked
                ? H1InlineBodyMode.Chunked
                : head.ContentLength > 0
                    ? H1InlineBodyMode.ContentLength
                    : head.ContentLength == 0
                        ? H1InlineBodyMode.None
                        : H1InlineBodyMode.UntilClose;

            _bodyRemaining = head.ContentLength;
            _chunkPhase = ChunkPhase.SizeLine;
            _chunkRemaining = 0;
            _trailerIndex = 0;
            if (head.CloseAfter)
            {
                _clientCloseAfter = true;
            }

            if (_bodyMode == H1InlineBodyMode.None)
            {
                // A bodiless response completes the exchange as soon as its head is out.
                Send(_originRead, 0, head.HeadLength);
                CompleteResponse();
                return;
            }

            ForwardHeadAndBody(head, read);
            return;
        }

        Forward(_originRead, 0, read);
    }

    /// <summary>
    ///     Sends the response head plus whatever body bytes arrived with it, in one write. Sending the body alone
    ///     would drop the head whenever the origin's head and body land in separate reads.
    /// </summary>
    private void ForwardHeadAndBody(in H1FlatResponseHead head, int read)
    {
        var bodyAvailable = read - head.HeadLength;
        switch (_bodyMode)
        {
            case H1InlineBodyMode.ContentLength:
            {
                var take = (int)Math.Min(bodyAvailable, _bodyRemaining);
                Send(_originRead, 0, head.HeadLength + take);
                _bodyRemaining -= take;
                if (_bodyRemaining <= 0)
                {
                    CompleteResponse();
                }

                return;
            }

            case H1InlineBodyMode.UntilClose:
                Send(_originRead, 0, read);
                return;

            case H1InlineBodyMode.Chunked:
                Send(_originRead, 0, head.HeadLength);
                if (bodyAvailable > 0)
                {
                    ConsumeChunked(_originRead, head.HeadLength, bodyAvailable);
                }

                return;

            default:
                Send(_originRead, 0, read);
                return;
        }
    }

    /// <summary>Forwards <paramref name="count" /> bytes from <paramref name="buffer" /> and advances framing state.</summary>
    private void Forward(byte[] buffer, int offset, int count)
    {
        var length = count - offset;
        if (length <= 0)
        {
            return;
        }

        switch (_bodyMode)
        {
            case H1InlineBodyMode.ContentLength:
            {
                // A body longer than the requested amount cannot happen: the origin sends exactly CL bytes.
                var take = (int)Math.Min(length, _bodyRemaining);
                Send(buffer, offset, take);
                _bodyRemaining -= take;
                if (_bodyRemaining <= 0)
                {
                    CompleteResponse();
                }

                return;
            }

            case H1InlineBodyMode.UntilClose:
                Send(buffer, offset, length);
                return;

            case H1InlineBodyMode.Chunked:
                ConsumeChunked(buffer, offset, length);
                return;

            default:
                Send(buffer, offset, length);
                return;
        }
    }

    /// <summary>
    ///     Streams a chunked body through a size/CRLF state machine. Every byte is forwarded verbatim, so the
    ///     client sees exactly what the origin sent; the state machine only decides when the body terminated.
    /// </summary>
    private void ConsumeChunked(byte[] buffer, int offset, int count)
    {
        var index = offset;
        var end = offset + count;
        var runStart = index;

        while (index < end)
        {
            if (_chunkPhase is ChunkPhase.Done)
            {
                index = end;
                break;
            }

            if (_chunkPhase == ChunkPhase.Data)
            {
                // Copy as much of this chunk's data as the current buffer holds.
                var available = end - index;
                var take = (int)Math.Min(available, _chunkRemaining);
                _chunkRemaining -= take;
                index += take;
                if (_chunkRemaining == 0)
                {
                    _chunkPhase = ChunkPhase.DataCr;
                }

                continue;
            }

            if (_chunkPhase == ChunkPhase.Trailer)
            {
                // The trailer section is forwarded verbatim until its terminating empty line.
                TrailerIndex = AdvanceTrailer(TrailerIndex, buffer[index]);
                index++;
                if (TrailerIndex == TrailerComplete)
                {
                    _chunkPhase = ChunkPhase.Done;
                }

                continue;
            }

            var b = buffer[index];
            index++;
            switch (_chunkPhase)
            {
                case ChunkPhase.SizeLine:
                    if (b == (byte)'\r')
                    {
                        _chunkPhase = ChunkPhase.SizeLineLf;
                        break;
                    }

                    if (b == (byte)'\n')
                    {
                        // Tolerate a bare-LF size terminator.
                        _chunkPhase = _chunkRemaining == 0 ? ChunkPhase.Trailer : ChunkPhase.Data;
                        break;
                    }

                    var digit = HexValue(b);
                    if (digit < 0)
                    {
                        // Not a valid chunk size: forward what has arrived, then close rather than mis-frame.
                        Send(buffer, runStart, index - runStart);
                        Drop();
                        return;
                    }

                    _chunkRemaining = (_chunkRemaining << 4) | (uint)digit;
                    break;

                case ChunkPhase.SizeLineLf:
                    // After the size line's CR the LF follows; a zero size starts the trailer section.
                    _chunkPhase = _chunkRemaining == 0 ? ChunkPhase.Trailer : ChunkPhase.Data;
                    TrailerIndex = 0;
                    break;

                case ChunkPhase.DataCr:
                    _chunkPhase = ChunkPhase.DataLf;
                    break;

                case ChunkPhase.DataLf:
                    // After the data CRLF a new size line begins.
                    _chunkRemaining = 0;
                    _chunkPhase = ChunkPhase.SizeLine;
                    break;
            }
        }

        if (index > runStart)
        {
            Send(buffer, runStart, index - runStart);
        }

        if (_chunkPhase == ChunkPhase.Done)
        {
            CompleteResponse();
        }
    }

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };

    private void CompleteResponse()
    {
        _bodyMode = H1InlineBodyMode.None;
        _requestPending = false;
        if (_clientCloseAfter)
        {
            // Everything is queued; the send path closes once it drains.
            if (_toClientLength <= _toClientOffset)
            {
                Drop();
            }

            return;
        }

        _awaitingInterimHead = false;
    }

    private void Send(byte[] buffer, int offset, int count)
    {
        // A previous batch must drain before the staging buffer can be refilled.
        if (_toClientLength > _toClientOffset)
        {
            FlushToClient();
            if (_toClientLength > _toClientOffset)
            {
                Fail();
                return;
            }
        }

        Buffer.BlockCopy(buffer, offset, _clientWrite, 0, count);
        _toClientLength = count;
        _toClientOffset = 0;
        FlushToClient();
        UpdateInterest();
    }

    private unsafe void FlushToOrigin()
    {
        while (_toOriginOffset < _toOriginLength)
        {
            nint sent;
            fixed (byte* buffer = _clientRead)
            {
                sent = LinuxEpollNative.Send(_origin, buffer + _toOriginOffset,
                    (nuint)(_toOriginLength - _toOriginOffset),
                    LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
            }

            if (sent > 0)
            {
                _toOriginOffset += (int)sent;
                continue;
            }

            if (sent < 0)
            {
                var err = Marshal.GetLastPInvokeError();
                if (err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr)
                {
                    return;
                }
            }

            Drop();
            return;
        }
    }

    private unsafe void FlushToClient()
    {
        while (_toClientOffset < _toClientLength)
        {
            nint sent;
            fixed (byte* buffer = _clientWrite)
            {
                sent = LinuxEpollNative.Send(_client, buffer + _toClientOffset,
                    (nuint)(_toClientLength - _toClientOffset),
                    LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
            }

            if (sent > 0)
            {
                _toClientOffset += (int)sent;
                continue;
            }

            if (sent < 0)
            {
                var err = Marshal.GetLastPInvokeError();
                if (err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr)
                {
                    return;
                }
            }

            Drop();
            return;
        }
    }

    /// <summary>
    ///     The origin answered something the inline relay cannot frame after the request was already spent, so the
    ///     pair cannot go back to the session path. Answer the client and close rather than mis-frame.
    /// </summary>
    private unsafe void Fail()
    {
        var status = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
        fixed (byte* buffer = status)
        {
            LinuxEpollNative.Send(_client, buffer, (nuint)status.Length,
                LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
        }

        Drop();
    }

    /// <summary>
    ///     Returns the untouched client descriptor to the session path. Only reached before any request byte was
    ///     consumed, so the session relay reads the stream from its first byte.
    /// </summary>
    private void HandOff(H1InlineHandoffReason reason)
    {
        var client = _client;
        var origin = _origin;
        _client = -1;
        _origin = -1;

        // Explicit descriptors: the fields are already cleared, so the stale-entry bug Detach guards against
        // would otherwise leave both dictionary entries and both epoll registrations behind.
        _shard.Detach(this, client, origin);
        if (origin >= 0)
        {
            LinuxEpollNative.Close(origin);
        }

        _reactor.Server.QueueInlineHandOff(_endPoint.EndPoint, client, reason);
    }
}

