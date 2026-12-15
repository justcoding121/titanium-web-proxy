using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Diagnostics;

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
    PartialBody = 10,
    OriginUnavailable = 11,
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
///     What a non-blocking <c>send</c> or <c>recv</c> result means for the relay.
///     <para>
///         This is separated from the syscall on purpose. The interesting cases — a short write, <c>EAGAIN</c>, or a
///         fatal error — are exactly the ones normal traffic does not produce, so the decision is a pure function that
///         a test can drive through every branch, while the hot path stays a single inlined call with no indirection.
///     </para>
/// </summary>
internal enum H1InlineIoOutcome : byte
{
    /// <summary>Every requested byte moved.</summary>
    Complete = 0,

    /// <summary>Some but not all bytes moved; the remainder must be staged.</summary>
    Partial = 1,

    /// <summary>Nothing moved and the call should be retried when the descriptor is ready again.</summary>
    Retry = 2,

    /// <summary>The peer is gone; the connection cannot continue.</summary>
    Fatal = 3,

    /// <summary>The peer closed its side cleanly (a zero-byte read).</summary>
    Closed = 4,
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
    private const uint ErrMask = LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup;

    private readonly H1InlineReactor.Shard _shard;
    private readonly H1InlineReactor _reactor;
    private readonly H1InlineEndpoint _endPoint;

    private readonly byte[] _clientRead = GC.AllocateUninitializedArray<byte>(ReadBufferBytes);
    private readonly byte[] _originRead = GC.AllocateUninitializedArray<byte>(ReadBufferBytes);

    /// <summary>
    ///     Staging for a request whose Host value has to be replaced. Only used when the listener carries a Host
    ///     override and the request's Host differs from it; the steady-state path sends straight from
    ///     <see cref="_clientRead" />.
    /// </summary>
    private readonly byte[] _originWrite = GC.AllocateUninitializedArray<byte>(ReadBufferBytes);

    /// <summary>
    ///     Staging buffer for bytes queued to the client. Separate from <see cref="_originRead" /> because the
    ///     response bytes are read *from* that buffer; staging into it would overlap the very range being copied.
    /// </summary>
    private readonly byte[] _clientWrite = GC.AllocateUninitializedArray<byte>(ReadBufferBytes);

    private int _client;
    private int _origin;
    private int _toOriginLength;
    private int _toOriginOffset;
    private byte[] _toOriginBuffer;
    private int _toClientLength;
    private int _toClientOffset;
    private bool _clientCloseAfter;
    private bool _requestPending;

    /// <summary>
    ///     True when the current request was a HEAD, whose response never carries a body regardless of the
    ///     Content-Length it advertises. Without this the relay would wait for a body the origin will not send.
    /// </summary>
    private bool _requestIsHead;
    private int _released;

    // Readability stays armed on both descriptors for the life of the connection, so a keep-alive exchange issues no
    // epoll_ctl at all: the interest genuinely does not change between "request in flight" and "waiting for one".
    // EPOLLOUT is the only bit that toggles, and it toggles only on a real short write. The parked flags exist for
    // the one case permanent arming cannot cover — an event that arrives while the side cannot be consumed, such as
    // a pipelined request this relay deliberately does not serve — where the bit is dropped until the blocking state
    // clears. That conversion is rare, so the amortised cost on a steady connection is zero.
    private uint _clientMask;
    private uint _originMask;
    private bool _clientReadParked;

    // Response framing progress.
    private H1InlineBodyMode _bodyMode;
    private long _bodyRemaining;
    private ChunkPhase _chunkPhase;
    private long _chunkRemaining;
    private int _trailerIndex;
    private bool _awaitingInterimHead;

    /// <summary>
    ///     Bytes at the front of <see cref="_originRead" /> that are an incomplete response head carried over from the
    ///     previous read. The origin can end a read in the middle of a head — typically the final head right after an
    ///     interim one — and discarding those bytes would leave the client waiting for a response that already arrived.
    /// </summary>
    private int _pendingOriginStart;

    // Request accounting for the metrics sink, mirroring what the asynchronous relay records per exchange.
    private long _exchangeStarted;
    private long _requestBytes;
    private long _responseBytes;
    private int _responseStatus;
    private bool _exchangeRecorded;

    // Origin-reuse recovery. The origin descriptor is dedicated to this pair, but the origin may still close it
    // between requests; a request already buffered here can then be replayed on a fresh dial, but only when repeating
    // it is safe and when no response byte has been forwarded yet.
    private bool _requestIdempotent;
    private bool _retriedOrigin;
    private bool _originResponseStarted;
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

    /// <summary>
    ///     Advances the trailer-section state machine one byte. Static and pure so a test can walk every state
    ///     transition directly: the arms that only appear when a trailer section carries real lines are hard to reach
    ///     through a socket, but they are the logic that decides whether a chunked body ever terminates.
    /// </summary>
    internal static int AdvanceTrailer(int state, byte b)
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
        SizeLineExtension = 7,
    }

    internal H1InlineConnection(H1InlineReactor.Shard shard, H1InlineReactor reactor, int client)
    {
        _shard = shard;
        _reactor = reactor;
        _endPoint = reactor.EndPoint;
        _client = client;
        _origin = -1;
        _toOriginBuffer = _clientRead;
    }

    internal int Client => _client;

    internal int Origin => _origin;

    internal bool Register()
    {
        // Only the client is registered up front: the origin dial is deferred to the first request, so a connection
        // that turns out to need the session path costs no origin accept at all.
        if (!_shard.Register(_client, InMask))
        {
            return false;
        }

        _clientMask = InMask;
        _originMask = 0;
        return true;
    }

    internal void Close()
    {
        RecordExchange();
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

            if (_origin >= 0 && (mask & InMask) != 0 && _toOriginLength <= _toOriginOffset)
            {
                if (_requestPending)
                {
                    ReadOrigin();
                }
                else
                {
                    // No request is outstanding, so the origin is idle-closing its end. That is normal for a dedicated
                    // descriptor and must not take the client down with it: close just this descriptor and dial a
                    // fresh one on the next request, which is what a pooled origin connection would do.
                    CloseOriginForRedial();
                }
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

        if (_client >= 0 && (mask & InMask) != 0 && _toClientLength <= _toClientOffset)
        {
            if (!_requestPending)
            {
                ReadClient();
            }
            else
            {
                // The response is still outstanding, so a readable client is either a pipelined request or a
                // half-close. Parking the read bit is what stops level-triggered epoll re-reporting it on every wait;
                // CompleteResponse re-arms it, and a half-close then surfaces as a zero-byte read that drops the pair.
                _clientReadParked = true;
            }
        }

        if (_client >= 0)
        {
            UpdateInterest();
        }
    }

    /// <summary>
    ///     Recomputes both descriptors' epoll interest and pushes it only where it actually changed.
    /// </summary>
    /// <remarks>
    ///     A steady keep-alive exchange must not cost an <c>epoll_ctl</c> at all, so each mask below is "what can this
    ///     side do right now" and comes out identical on every request of a healthy connection: the client is always
    ///     readable, and once the request has fully left, so is the origin. A bit only toggles on a genuinely rare
    ///     transition — a request write that hit <c>EAGAIN</c> and needs EPOLLOUT, a response write that hit
    ///     <c>EAGAIN</c>, or a pipelined request this serial relay parks.
    ///     <para>
    ///         <c>EPOLLRDHUP</c> is deliberately not part of the interest set. A half-close is already reported by
    ///         EPOLLIN followed by a zero-byte read, and a level-triggered RDHUP would re-fire on a descriptor we are
    ///         intentionally not reading yet (a response still outstanding), which is a spin loop rather than a signal.
    ///     </para>
    /// </remarks>
    private void UpdateInterest()
    {
        if (_client < 0)
        {
            return;
        }

        // The client is readable whenever nothing of a previous response is still queued. A parked read stays off
        // until the response completes, because re-arming it would only re-report the pipelined bytes. While response
        // bytes are still queued the read must stay off too: the relay cannot consume a request mid-response, so a
        // level-triggered EPOLLIN there would re-fire on every wait. The flush recomputes this and re-arms the read.
        var clientMask = InMask;
        if (_toClientLength > _toClientOffset)
        {
            clientMask = OutMask;
        }

        if (_clientReadParked)
        {
            clientMask &= ~InMask;
        }

        var clientChanged = clientMask != _clientMask;
        if (clientChanged)
        {
            if (!_shard.Modify(_client, clientMask))
            {
                Drop();
                return;
            }

            _clientMask = clientMask;
        }

        // No origin descriptor means the origin idle-closed its end and a replacement is dialed on the next request;
        // there is nothing to arm until then.
        if (_origin < 0)
        {
            return;
        }

        // The origin is only read once the whole request has left and nothing is still queued for the client. Reading
        // a response while unsent client bytes remain would need a second staging buffer and, without one, the relay
        // would have to drop the pair on the next send — which loses body bytes under sustained backpressure. Gating
        // the read here is what makes a slow client throttle the origin instead.
        var originMask = InMask;
        if (_toOriginLength > _toOriginOffset)
        {
            originMask |= OutMask;
            originMask &= ~InMask;
        }
        else if (_toClientLength > _toClientOffset)
        {
            originMask &= ~InMask;
        }

        if (originMask == _originMask)
        {
            return;
        }

        if (!_shard.Modify(_origin, originMask))
        {
            Drop();
            return;
        }

        _originMask = originMask;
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

        // The asterisk form (`OPTIONS *`) names the server, not a resource, and the asynchronous relay hands it to the
        // session path. Relaying it verbatim would send a request line the origin's router cannot place.
        if (head.TargetLength == 1 && head.TargetOffset >= 0
            && head.TargetOffset < peeked && _clientRead[head.TargetOffset] == (byte)'*')
        {
            HandOff(H1InlineHandoffReason.RequiresRewrite);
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
            // The whole request is not in the buffer yet. The session path streams a request body and can answer an
            // origin's early response before the body finishes; this relay cannot, and waiting here would deadlock a
            // client that is waiting for that early response. Nothing has been consumed, so hand the connection over.
            HandOff(H1InlineHandoffReason.PartialBody);
            return;
        }

        // The origin may have idle-closed its end after the previous exchange; dial a replacement before consuming the
        // request, so a dial failure can still hand the untouched client to the session path for its 502.
        if (_origin < 0 && !TryDialOriginNow())
        {
            HandOff(H1InlineHandoffReason.OriginUnavailable);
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

        // The listener's lane substitutes the Host value the session path would send. Applying it here is what makes
        // the verbatim relay byte-identical to that path; a request already carrying the target Host costs nothing.
        _clientCloseAfter = head.CloseAfter;
        _requestPending = true;
        _requestIsHead = head.IsHead;
        _requestIdempotent = head.IsIdempotent;
        _retriedOrigin = false;
        _originResponseStarted = false;
        _pendingOriginStart = 0;

        // Always stamped: the exchange counter is observable state an operator and the tests both read, so it must
        // not depend on whether a metrics sink happens to be attached.
        _exchangeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        _requestBytes = total;
        _responseBytes = 0;
        _responseStatus = 0;
        _exchangeRecorded = false;
        _toOriginBuffer = BuildRequestForOrigin(head, total, out var sendLength);
        _toOriginLength = sendLength;
        _toOriginOffset = 0;
        FlushToOrigin();
        UpdateInterest();
    }

    /// <summary>
    ///     Returns the buffer holding the request bytes for the origin, appending the listener's Host substitution
    ///     when the request needs one, and reports how many of those bytes to send.
    /// </summary>
    /// <remarks>
    ///     A request whose Host already matches goes out straight from the read buffer. So does an equal-length
    ///     substitution, because rewriting the value in place preserves the head length, every later offset, and the
    ///     single-send shape. Only a length change needs the staging buffer, and it is still one copy, not a head
    ///     reassembly.
    /// </remarks>
    /// <summary>
    ///     Releases the origin descriptor after the origin closed it while idle, leaving the client side untouched.
    ///     The next request dials a replacement, so a keep-alive client survives an origin idle timeout exactly as it
    ///     would through a pooled origin connection.
    /// </summary>
    private void CloseOriginForRedial()
    {
        if (_origin < 0)
        {
            return;
        }

        var stale = _origin;
        _origin = -1;
        _originMask = 0;
        _shard.Detach(this, client: -1, origin: stale);
        LinuxEpollNative.Close(stale);
    }

    private byte[] BuildRequestForOrigin(in H1FlatRequestHead head, int length, out int sendLength)
    {
        sendLength = length;
        if (_endPoint.Lane.HostOverrideBytes is not { Length: > 0 } hostOverride || head.HostValueOffset < 0)
        {
            return _clientRead;
        }

        var message = _clientRead.AsSpan(0, length);
        var actual = message.Slice(head.HostValueOffset, head.HostValueLength);
        if (H1FlatWireRelay.HostBytesEqual(actual, hostOverride))
        {
            return _clientRead;
        }

        if (actual.Length == hostOverride.Length)
        {
            hostOverride.CopyTo(_clientRead.AsSpan(head.HostValueOffset, hostOverride.Length));
            return _clientRead;
        }

        sendLength = H1FlatWireRelay.SpliceHostValue(_originWrite, message, head.HostValueOffset,
            head.HostValueLength, hostOverride);
        return _originWrite;
    }

    // ---- origin -> client -------------------------------------------------

    private unsafe void ReadOrigin()
    {
        // Start the read after any head fragment carried over from the previous read, so that fragment is not
        // overwritten and can be completed rather than lost.
        var carry = _pendingOriginStart;
        int received;
        fixed (byte* buffer = _originRead)
        {
            received = (int)LinuxEpollNative.Recv(_origin, buffer + carry,
                (nuint)(ReadBufferBytes - carry), LinuxEpollNative.MsgDontWait);
        }

        if (received == 0)
        {
            // The origin closed without answering. A dedicated origin descriptor goes stale the moment the origin
            // idles it out, so an idempotent request that has had nothing forwarded yet is replayed on a fresh dial
            // instead of failing the client. A non-idempotent request is never repeated.
            if (TryReplayOnFreshOrigin())
            {
                return;
            }

            // A close-delimited body ends here; everything buffered has already been forwarded.
            Drop();
            return;
        }

        if (received < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr)
            {
                return;
            }

            Drop();
            return;
        }

        var read = carry + received;
        _pendingOriginStart = 0;

        // The origin may answer an interim head and the final head in one read (a `100 Continue` written immediately
        // before the response is the common case). Processing the buffer as a stream, rather than assuming one head
        // per read, is what keeps the final response from being discarded with the interim one.
        var offset = 0;
        while (offset < read)
        {
            if (_bodyMode != H1InlineBodyMode.None && !_awaitingInterimHead)
            {
                // Forward treats its third argument as the absolute end offset within the buffer.
                Forward(_originRead, offset, read);
                return;
            }

            var remaining = read - offset;
            var head = H1FlatWireRelay.TryScanResponseHead(_originRead.AsSpan(offset, remaining));
            if (head.Kind == H1FlatHeadKind.NeedMore)
            {
                if (remaining >= ReadBufferBytes)
                {
                    // A head that fills the whole buffer without a terminator can never be framed here, and the
                    // request is spent, so the pair cannot go back to the session path; fail rather than mis-frame.
                    Fail();
                    return;
                }

                // A head that continues past this read is ordinary, whether it is the first head or the final one after
                // an interim head. Move the fragment to the front so the next read completes it instead of losing it.
                if (offset > 0)
                {
                    Buffer.BlockCopy(_originRead, offset, _originRead, 0, remaining);
                }

                _pendingOriginStart = remaining;
                return;
            }

            if (head.Kind == H1FlatHeadKind.Fallback)
            {
                Fail();
                return;
            }

            if (head.IsInterim && head.StatusCode != 101)
            {
                // Forward the interim head and keep scanning this same read for the final one.
                Send(_originRead, offset, head.HeadLength);
                offset += head.HeadLength;
                _awaitingInterimHead = true;
                continue;
            }

            if (head.IsInterim)
            {
                // 101 Switching Protocols is an upgrade: the client must see the origin's head exactly as sent, but
                // this relay cannot frame a tunnelled byte stream and the request is already spent, so the pair is
                // closed after the head rather than answered with an error the origin never produced.
                Send(_originRead, offset, head.HeadLength);
                _responseStatus = head.StatusCode;
                Drop();
                return;
            }

            _awaitingInterimHead = false;
            _responseStatus = head.StatusCode;
            _originResponseStarted = true;

            // 204 and 304 are bodiless by definition (RFC 9110 §6.4.1): no Content-Length and no chunked framing
            // follows, so treating a missing length as "until close" would park the client until the origin happened
            // to hang up. The same applies to a response to a HEAD request, which never carries a body regardless of
            // what its Content-Length advertises.
            var bodilessStatus = head.StatusCode is 204 or 304;
            _bodyMode = bodilessStatus || (_requestIsHead && !head.IsInterim)
                ? H1InlineBodyMode.None
                : head.IsChunked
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
                // A bodiless response completes the exchange as soon as its head is out. This relay serves one request
                // at a time, so anything after the head is not a response to a request we sent; stop here rather than
                // try to frame it.
                Send(_originRead, offset, head.HeadLength);
                CompleteResponse();
                return;
            }

            ForwardHeadAndBody(head, offset, read);
            return;
        }
    }

    /// <summary>
    ///     Sends the response head plus whatever body bytes arrived with it, in one write. Sending the body alone
    ///     would drop the head whenever the origin's head and body land in separate reads.
    /// </summary>
    /// <param name="head">The scanned head, whose lengths are relative to <paramref name="offset" />.</param>
    /// <param name="offset">Where the head starts, which is non-zero after an interim head in the same read.</param>
    /// <param name="read">Total bytes valid in the read buffer.</param>
    private void ForwardHeadAndBody(in H1FlatResponseHead head, int offset, int read)
    {
        var available = read - offset;
        var bodyAvailable = available - head.HeadLength;
        switch (_bodyMode)
        {
            case H1InlineBodyMode.ContentLength:
            {
                var take = (int)Math.Min(bodyAvailable, _bodyRemaining);
                Send(_originRead, offset, head.HeadLength + take);
                _bodyRemaining -= take;
                if (_bodyRemaining <= 0)
                {
                    CompleteResponse();
                }

                return;
            }

            case H1InlineBodyMode.UntilClose:
                Send(_originRead, offset, available);
                return;

            case H1InlineBodyMode.Chunked:
                Send(_originRead, offset, head.HeadLength);
                if (bodyAvailable > 0)
                {
                    ConsumeChunked(_originRead, offset + head.HeadLength, bodyAvailable);
                }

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

                    // A bare LF is not a chunk-size terminator. The rest of this codebase already refuses bare LF in
                    // HTTP/1 framing (the scanner rejects such a head outright, and chunked framing is the classic
                    // smuggling vector), so it falls through to the hex check below and ends the connection rather
                    // than being half-tolerated here. Half-tolerance was worse than either option: DataCr/DataLf
                    // consume one byte each, so a single LF made the state machine eat the first byte of the next
                    // size line and hang the client.

                    if (b == (byte)';')
                    {
                        // Chunk extensions follow the size (`5;foo=bar`). They are forwarded verbatim and carry no
                        // framing meaning here, but treating the whole line as hex would drop the connection.
                        _chunkPhase = ChunkPhase.SizeLineExtension;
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

                case ChunkPhase.SizeLineExtension:
                    // Skip the extension bytes up to the line terminator; the size already recorded is what counts.
                    // Only CR is a terminator, matching the strict CRLF requirement everywhere else in this machine.
                    if (b == (byte)'\r')
                    {
                        _chunkPhase = ChunkPhase.SizeLineLf;
                    }
                    else if (b == (byte)'\n')
                    {
                        // A bare LF inside an extension is not a terminator either; end the connection rather than
                        // enter Data a byte early, which would mis-frame every subsequent chunk boundary.
                        Send(buffer, runStart, index - runStart);
                        Drop();
                        return;
                    }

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

    /// <summary>
    ///     Hex digit value for a chunk-size byte, or <c>-1</c> when the byte is not a hex digit. Internal so a test can
    ///     assert the digit table directly: a wrong value here silently corrupts every chunked body.
    /// </summary>
    internal static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };

    /// <summary>
    ///     Classifies a <c>send</c> result. <paramref name="sent" /> is the return value and <paramref name="errno" />
    ///     the value of <c>errno</c> when it was negative.
    /// </summary>
    internal static H1InlineIoOutcome ClassifySend(nint sent, int count, int errno)
    {
        if (sent > 0)
        {
            return sent == count ? H1InlineIoOutcome.Complete : H1InlineIoOutcome.Partial;
        }

        if (sent < 0)
        {
            // EAGAIN/EWOULDBLOCK and EINTR are "try again when the descriptor is ready"; anything else is fatal.
            return errno is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr
                ? H1InlineIoOutcome.Retry
                : H1InlineIoOutcome.Fatal;
        }

        // A zero-byte send is not a documented result; treat it as retry rather than a silent success.
        return H1InlineIoOutcome.Retry;
    }

    /// <summary>Classifies a <c>recv</c> result. A zero-byte read is a clean peer close.</summary>
    internal static H1InlineIoOutcome ClassifyRecv(nint received, int errno)
    {
        if (received > 0)
        {
            return H1InlineIoOutcome.Complete;
        }

        if (received == 0)
        {
            return H1InlineIoOutcome.Closed;
        }

        return errno is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr
            ? H1InlineIoOutcome.Retry
            : H1InlineIoOutcome.Fatal;
    }

    /// <summary>
    ///     Records the exchange in the metrics sink exactly once. Every terminal path funnels through here — normal
    ///     completion, the 502 fallback, and the shard's shutdown sweep — so a connection that ends early is still
    ///     attributed, and one that never relayed a request records nothing at all.
    /// </summary>
    private void RecordExchange()
    {
        if (_exchangeRecorded || _exchangeStarted == 0)
        {
            return;
        }

        _exchangeRecorded = true;
        Interlocked.Increment(ref H1InlineReactor.Exchanges);
        H1FlatWireRelay.NoteInlineExchange(_reactor.Server, _responseStatus, _exchangeStarted,
            _requestBytes, _responseBytes, _endPoint.Lane.RouteId, _endPoint.Lane.ClusterId);
    }

    /// <summary>
    ///     Dials a fresh origin descriptor, replacing the one this pair owns. Returns <see langword="false" /> when the
    ///     dial fails, in which case the caller keeps whatever descriptor state it had.
    /// </summary>
    private bool TryDialOriginNow()
    {
        var fresh = _endPoint.TryDialOrigin();
        if (fresh < 0)
        {
            return false;
        }

        H1InlineNative.PrepareDescriptor(fresh);

        var stale = _origin;
        if (stale >= 0)
        {
            _shard.Detach(this, client: -1, origin: stale);
            LinuxEpollNative.Close(stale);
        }

        _origin = fresh;
        _originMask = InMask;
        if (!_shard.Register(fresh, InMask))
        {
            LinuxEpollNative.Close(fresh);
            _origin = -1;
            return false;
        }

        _shard.Attach(this, _client, fresh);
        return true;
    }

    /// <summary>
    ///     Re-dials the origin and replays the buffered request when that is provably safe: the request is idempotent,
    ///     it has not been replayed yet, and no response byte has reached the client. Any other case leaves the pair
    ///     to close, which is what the session path does for a non-repeatable request.
    /// </summary>
    private bool TryReplayOnFreshOrigin()
    {
        if (_retriedOrigin || !_requestIdempotent || _originResponseStarted || !_requestPending)
        {
            return false;
        }

        if (!TryDialOriginNow())
        {
            return false;
        }

        _retriedOrigin = true;

        // The request bytes are still in the buffer they were sent from, so the replay is a straight re-send.
        _toOriginOffset = 0;
        FlushToOrigin();
        UpdateInterest();
        return true;
    }

    private void CompleteResponse()
    {
        _bodyMode = H1InlineBodyMode.None;
        _requestPending = false;

        // A pipelined request parked the client's read bit while this response was outstanding; the exchange is over,
        // so the next request can be read again.
        _clientReadParked = false;

        // Same accounting the asynchronous relay writes, so an inline listener does not silently lose its requests.
        RecordExchange();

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

    /// <summary>
    ///     Sends <paramref name="count" /> bytes to the client. The common case — the whole read fits in the socket
    ///     buffer — goes out directly from the origin read buffer with no copy. Only a short write stages the
    ///     remainder, because the read buffer is about to be reused for the next read.
    /// </summary>
    private unsafe void Send(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return;
        }

        _responseBytes += count;

        // A previous batch must drain before anything new is written, or the client would see bytes out of order.
        if (_toClientLength > _toClientOffset)
        {
            FlushToClient();
            if (_toClientLength > _toClientOffset)
            {
                Fail();
                return;
            }
        }

        nint sent;
        fixed (byte* pointer = buffer)
        {
            sent = LinuxEpollNative.Send(_client, pointer + offset, (nuint)count,
                LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
        }

        var outcome = sent < 0
            ? ClassifySend(sent, count, Marshal.GetLastPInvokeError())
            : ClassifySend(sent, count, 0);

        switch (outcome)
        {
            case H1InlineIoOutcome.Complete:
                // Fully written: no copy, no queued state, and the interest recompute finds nothing to change.
                return;

            case H1InlineIoOutcome.Fatal:
                Drop();
                return;

            case H1InlineIoOutcome.Retry:
                sent = 0;
                break;
        }

        // Partial: stage the rest so the read buffer is free for the next read, and arm EPOLLOUT for the remainder.
        var pending = count - (int)sent;
        Buffer.BlockCopy(buffer, offset + (int)sent, _clientWrite, 0, pending);
        _toClientLength = pending;
        _toClientOffset = 0;
        UpdateInterest();
    }

    private unsafe void FlushToOrigin()
    {
        var bufferSource = _toOriginBuffer;
        while (_toOriginOffset < _toOriginLength)
        {
            nint sent;
            fixed (byte* buffer = bufferSource)
            {
                sent = LinuxEpollNative.Send(_origin, buffer + _toOriginOffset,
                    (nuint)(_toOriginLength - _toOriginOffset),
                    LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
            }

            var outcome = sent < 0
                ? ClassifySend(sent, _toOriginLength - _toOriginOffset, Marshal.GetLastPInvokeError())
                : ClassifySend(sent, _toOriginLength - _toOriginOffset, 0);

            switch (outcome)
            {
                case H1InlineIoOutcome.Complete:
                case H1InlineIoOutcome.Partial:
                    _toOriginOffset += (int)sent;
                    continue;
                case H1InlineIoOutcome.Retry:
                    return;
                default:
                    Drop();
                    return;
            }
        }
    }

    private unsafe void FlushToClient()
    {
        while (_toClientOffset < _toClientLength)
        {
            var remaining = _toClientLength - _toClientOffset;
            nint sent;
            fixed (byte* buffer = _clientWrite)
            {
                sent = LinuxEpollNative.Send(_client, buffer + _toClientOffset,
                    (nuint)remaining,
                    LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
            }

            var outcome = sent < 0
                ? ClassifySend(sent, remaining, Marshal.GetLastPInvokeError())
                : ClassifySend(sent, remaining, 0);

            switch (outcome)
            {
                case H1InlineIoOutcome.Complete:
                case H1InlineIoOutcome.Partial:
                    _toClientOffset += (int)sent;
                    continue;
                case H1InlineIoOutcome.Retry:
                    return;
                default:
                    Drop();
                    return;
            }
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

        // The exchange ended without a usable origin response, so record it as a failure rather than losing it.
        _responseStatus = 502;
        Drop();
    }

    /// <summary>
    ///     Returns the untouched client descriptor to the session path. Only reached before any request byte was
    ///     consumed, so the session relay reads the stream from its first byte.
    /// </summary>
    private void HandOff(H1InlineHandoffReason reason)
    {
        // Inline's own counter: the shared flat counter measures the asynchronous relay's handoffs, and a test that
        // asserts it stayed at zero must not be perturbed by this path declining a connection.
        Interlocked.Increment(ref H1InlineReactor.Handoffs);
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

