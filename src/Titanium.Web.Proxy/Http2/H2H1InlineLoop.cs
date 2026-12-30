using System;

namespace Titanium.Web.Proxy.Http2;

/// <summary>Outcome of one non-blocking inline descriptor operation.</summary>
internal enum H2H1InlineIoStatus
{
    /// <summary>The operation transferred at least one byte.</summary>
    Progress = 0,

    /// <summary>The descriptor would block; arm the matching interest bit and return to the loop.</summary>
    WouldBlock = 1,

    /// <summary>The peer closed the descriptor.</summary>
    Closed = 2
}

/// <summary>
///     Detached downstream TLS/HTTP2 leg for one admitted inline connection. It owns the detached TLS
///     protector pair and moves already-decrypted plaintext to and from the loop; implementations never block
///     and never allocate. The owning loop thread is the only caller.
/// </summary>
internal interface IH2H1InlineDownstreamLeg
{
    /// <summary>Reads decrypted plaintext into <paramref name="destination" /> without blocking.</summary>
    H2H1InlineIoStatus ReadPlaintext(Span<byte> destination, out int read);

    /// <summary>Encrypts and writes plaintext to the downstream socket without blocking.</summary>
    H2H1InlineIoStatus WritePlaintext(ReadOnlySpan<byte> source, out int written);

    /// <summary>Releases the downstream leg's descriptor and TLS state when the loop is disposed.</summary>
    void Close()
    {
    }
}

/// <summary>
///     One pinned cleartext HTTP/1 origin leg for an inline connection. It models the reactor-registered
///     h1c origin descriptor and never blocks or awaits. The owning loop thread is the only caller.
/// </summary>
internal interface IH2H1InlineOriginLeg
{
    /// <summary>Writes request bytes to the origin socket without blocking.</summary>
    H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int written);

    /// <summary>Reads response bytes from the origin socket without blocking.</summary>
    H2H1InlineIoStatus Read(Span<byte> destination, out int read);

    /// <summary>Closes the origin descriptor when a response carried <c>Connection: close</c>.</summary>
    void Close();
}

/// <summary>
///     Descriptor interest bits the owning reactor registers in its epoll set (level-triggered). A "wait" in
///     the inline loop is always one of these bits; it is never an await, a waiter, or a timer.
/// </summary>
[Flags]
internal enum H2H1InlineInterest
{
    None = 0,
    DownstreamRead = 1,
    DownstreamWrite = 2,
    OriginRead = 4,
    OriginWrite = 8
}

/// <summary>Lifecycle state of the single-response inline H2→H1c loop skeleton.</summary>
internal enum H2H1InlineLoopState
{
    /// <summary>Reading the downstream H2 request frames and writing the request to the origin.</summary>
    Open = 0,

    /// <summary>Waiting for and parsing the origin HTTP/1 response head.</summary>
    ResponseHead = 1,

    /// <summary>Relaying the origin Content-Length response body as H2 DATA frames.</summary>
    ResponseBody = 2,

    /// <summary>The send credit ledger is dry; origin read interest is paused until a WINDOW_UPDATE grants credit.</summary>
    FlowBlocked = 3,

    /// <summary>The single coalesced response has been framed and the stream released.</summary>
    Completed = 4,

    /// <summary>An error ended the exchange; no further frames are produced.</summary>
    Failed = 5
}

/// <summary>
///     Loop-affine non-blocking state machine for one admitted H2→H1c connection skeleton. It owns a detached
///     downstream TLS/H2 leg and one pinned h1c origin leg, feeds decrypted client plaintext through
///     <see cref="H2H1InlineConnectionState" />, stages origin request bytes through the Slice 3 request-body
///     machine's origin sink, parses one coalesced Content-Length origin response head with
///     <see cref="H2H1HpackResponseReader.TryParseInline" />, and frames HEADERS plus DATA inline. There is no
///     await, no <see cref="System.Threading.Tasks.Task" />, no <c>System.IO.Pipelines</c>, and no lock: every
///     wait is an <see cref="H2H1InlineInterest" /> bit and every resume is a re-entry from an event. All
///     buffers are rented from <see cref="Http2WireBufferPool" /> at no more than 65,536 bytes (small object
///     heap, zero large object heap). When configured with a dial instead of a pre-pinned origin, the first request
///     starts one non-blocking origin dial and holds the staged request bytes until <c>EPOLLOUT</c> completes it.
///     This skeleton intentionally handles one stream and one response shape; chunked bodies and connection
///     admission are later slices.
/// </summary>
internal sealed class H2H1InlineLoop : IH2H1InlineControlSink, IDisposable
{
    private const int BufferBytes = H2H1InlineConnectionState.BufferBytes;
    private const int PlaintextBytes = 16_384;
    private const int HpackBytes = 16_384;
    private const int DefaultMaxConcurrentStreams = 128;

    private sealed class NoopOriginSink : IH2H1InlineOriginSink
    {
        internal static readonly NoopOriginSink Instance = new();

        public void Write(ReadOnlySpan<byte> data)
        {
        }
    }

    private sealed class StreamOriginSink : IH2H1InlineOriginSink
    {
        private readonly H2H1InlineLoop owner;
        private readonly int streamId;

        internal StreamOriginSink(H2H1InlineLoop owner, int streamId)
        {
            this.owner = owner;
            this.streamId = streamId;
        }

        public void Write(ReadOnlySpan<byte> data) => owner.AppendOriginWrite(streamId, data);
    }

    private readonly IH2H1InlineDownstreamLeg downstream;
    private readonly IH2H1InlineOriginDialOps? dialOps;
    private readonly Func<int, IH2H1InlineOriginLeg>? originLegFactory;
    private readonly byte[] originAddress;
    private readonly int connectTimeoutMilliseconds;
    private readonly Func<long> nowMilliseconds;
    private readonly H2H1InlineConnectionState connectionState;
    private IH2H1InlineOriginLeg? origin;
    private H2H1InlineOriginDial? dial;
    private readonly byte[] downstreamPlaintext;
    private readonly byte[] downstreamSend;
    private readonly byte[] originWrite;
    private readonly byte[] originRead;
    private readonly byte[] hpack;
    private int downstreamSendStart;
    private int downstreamSendEnd;
    private int originWriteStart;
    private int originWriteEnd;
    private int originReadFilled;
    private int activeStreamId;
    private long responseContentLength;
    private long responseBodyEmitted;
    private bool responseChunked;
    private H2H1InlineChunkPhase chunkPhase;
    private long chunkRemaining;
    private bool awaitingResponse;
    private bool closeOriginAfterResponse;
    private bool disposed;

    private enum H2H1InlineChunkPhase
    {
        SizeLine = 0,
        Data = 1,
        DataCrlf = 2,
        Trailers = 3
    }

    internal H2H1InlineLoop(
        IH2H1InlineDownstreamLeg downstream,
        IH2H1InlineOriginLeg origin,
        int maxConcurrentStreams = DefaultMaxConcurrentStreams)
        : this(
            downstream,
            origin ?? throw new ArgumentNullException(nameof(origin)),
            null,
            null,
            Array.Empty<byte>(),
            -1,
            ReadClock,
            maxConcurrentStreams)
    {
    }

    internal H2H1InlineLoop(
        IH2H1InlineDownstreamLeg downstream,
        IH2H1InlineOriginDialOps dialOps,
        ReadOnlySpan<byte> originAddress,
        Func<int, IH2H1InlineOriginLeg> originLegFactory,
        int connectTimeoutMilliseconds,
        Func<long>? nowMilliseconds = null,
        int maxConcurrentStreams = DefaultMaxConcurrentStreams)
        : this(
            downstream,
            null,
            dialOps ?? throw new ArgumentNullException(nameof(dialOps)),
            originLegFactory ?? throw new ArgumentNullException(nameof(originLegFactory)),
            originAddress.ToArray(),
            connectTimeoutMilliseconds,
            nowMilliseconds ?? ReadClock,
            maxConcurrentStreams)
    {
    }

    private H2H1InlineLoop(
        IH2H1InlineDownstreamLeg downstream,
        IH2H1InlineOriginLeg? pinnedOrigin,
        IH2H1InlineOriginDialOps? dialOps,
        Func<int, IH2H1InlineOriginLeg>? originLegFactory,
        byte[] originAddress,
        int connectTimeoutMilliseconds,
        Func<long> nowMilliseconds,
        int maxConcurrentStreams)
    {
        this.downstream = downstream ?? throw new ArgumentNullException(nameof(downstream));
        origin = pinnedOrigin;
        this.dialOps = dialOps;
        this.originLegFactory = originLegFactory;
        this.originAddress = originAddress;
        this.connectTimeoutMilliseconds = connectTimeoutMilliseconds;
        this.nowMilliseconds = nowMilliseconds;
        connectionState = new H2H1InlineConnectionState(
            this,
            maxConcurrentStreams,
            BufferBytes,
            CreateOriginSink);
        downstreamPlaintext = Http2WireBufferPool.Shared.Rent(PlaintextBytes);
        downstreamSend = Http2WireBufferPool.Shared.Rent(BufferBytes);
        originWrite = Http2WireBufferPool.Shared.Rent(BufferBytes);
        originRead = Http2WireBufferPool.Shared.Rent(BufferBytes);
        hpack = Http2WireBufferPool.Shared.Rent(HpackBytes);
        UpdateInterest();
    }

    private static long ReadClock() => Environment.TickCount64;

    /// <summary>Descriptor interest bits the owning reactor must register right now.</summary>
    internal H2H1InlineInterest Interest { get; private set; }

    /// <summary>Current lifecycle state of the loop skeleton.</summary>
    internal H2H1InlineLoopState State { get; private set; } = H2H1InlineLoopState.Open;

    /// <summary>Human-readable cause when <see cref="State" /> is <see cref="H2H1InlineLoopState.Failed" />.</summary>
    internal string? FailureReason { get; private set; }

    /// <summary>Stream id of the single pinned origin exchange, or 0 before the first request HEADERS.</summary>
    internal int ActiveStreamId => activeStreamId;

    /// <summary>Non-blocking downstream send-credit ledger owned by the connection state.</summary>
    internal H2H1InlineFlow Flow => connectionState.Flow;

    /// <summary>In-flight origin dial owned by the loop, or null when no dial is connecting.</summary>
    internal H2H1InlineOriginDial? OriginDial => dial;

    /// <summary>Reactor event: the downstream descriptor is readable (EPOLLIN).</summary>
    internal void OnDownstreamReadable()
    {
        if (disposed || State == H2H1InlineLoopState.Failed)
            return;

        while (true)
        {
            var status = downstream.ReadPlaintext(downstreamPlaintext, out var read);
            if (status == H2H1InlineIoStatus.Progress && read > 0)
            {
                connectionState.Feed(downstreamPlaintext.AsSpan(0, read));
                if (connectionState.IsFailed)
                {
                    Fail("HTTP/2 connection failed with " + connectionState.FailureErrorCode + ".");
                    return;
                }

                continue;
            }

            if (status == H2H1InlineIoStatus.Closed)
            {
                Fail("Downstream descriptor closed before the exchange completed.");
                return;
            }

            break;
        }

        Drive();
    }

    /// <summary>Reactor event: the downstream descriptor is writable (EPOLLOUT).</summary>
    internal void OnDownstreamWritable()
    {
        if (disposed || State == H2H1InlineLoopState.Failed)
            return;

        FlushDownstream();
        Drive();
    }

    /// <summary>Reactor event: the pinned origin descriptor is readable (EPOLLIN).</summary>
    internal void OnOriginReadable()
    {
        if (disposed || State == H2H1InlineLoopState.Failed)
            return;

        Drive();
    }

    /// <summary>
    ///     Reactor event: the pinned origin descriptor is writable (EPOLLOUT). While an origin dial is in flight
    ///     this completes the non-blocking connect first, then drains staged request bytes through the new leg.
    /// </summary>
    internal void OnOriginWritable()
    {
        if (disposed || State == H2H1InlineLoopState.Failed)
            return;

        if (dial is not null)
        {
            var status = dial.Status == H2H1InlineDialStatus.Dialing
                ? dial.OnWritable()
                : dial.Status;
            if (status == H2H1InlineDialStatus.Failed)
            {
                FailOriginDial();
                return;
            }

            if (status == H2H1InlineDialStatus.Connected)
            {
                AdoptConnectedOriginDial();
                if (State == H2H1InlineLoopState.Failed)
                    return;
            }
        }

        FlushOriginWrite();
        Drive();
    }

    /// <summary>
    ///     Reactor timeout tick: fails this loop when its in-flight origin dial connect deadline has expired.
    ///     Returns true only when this call expired the dial.
    /// </summary>
    internal bool CheckOriginDialDeadline(long nowMilliseconds)
    {
        if (disposed || State == H2H1InlineLoopState.Failed || dial is null)
            return false;

        if (!dial.CheckDeadline(nowMilliseconds))
            return false;

        FailOriginDial();
        return true;
    }

    public void WriteControlFrame(ReadOnlySpan<byte> frame)
    {
        if (disposed || State == H2H1InlineLoopState.Failed || frame.IsEmpty)
            return;

        AppendDownstream(frame);
        FlushDownstream();
    }

    private IH2H1InlineOriginSink CreateOriginSink(int streamId)
    {
        if (State == H2H1InlineLoopState.Failed)
            return NoopOriginSink.Instance;

        if (activeStreamId == 0)
            activeStreamId = streamId;
        else if (activeStreamId != streamId)
        {
            Fail("The inline loop skeleton relays a single pinned origin stream.");
            return NoopOriginSink.Instance;
        }

        if (!EnsureOriginReady())
            return NoopOriginSink.Instance;

        awaitingResponse = true;
        return new StreamOriginSink(this, streamId);
    }

    private bool EnsureOriginReady()
    {
        if (origin is not null)
            return true;

        if (dial is null)
        {
            if (dialOps is null || originLegFactory is null)
            {
                Fail("No origin leg or origin dial is configured for this inline loop.");
                return false;
            }

            dial = new H2H1InlineOriginDial(dialOps, connectTimeoutMilliseconds);
        }

        if (dial.Status == H2H1InlineDialStatus.NotStarted)
        {
            var status = dial.Start(originAddress, nowMilliseconds());
            if (status == H2H1InlineDialStatus.Failed)
            {
                FailOriginDial();
                return false;
            }

            if (status == H2H1InlineDialStatus.Connected)
            {
                AdoptConnectedOriginDial();
                return origin is not null && State != H2H1InlineLoopState.Failed;
            }
        }
        else if (dial.Status == H2H1InlineDialStatus.Failed)
        {
            FailOriginDial();
            return false;
        }
        else if (dial.Status == H2H1InlineDialStatus.Connected)
        {
            AdoptConnectedOriginDial();
            return origin is not null && State != H2H1InlineLoopState.Failed;
        }

        UpdateInterest();
        return true;
    }

    private void AdoptConnectedOriginDial()
    {
        var current = dial;
        if (current is null)
            return;

        var descriptor = current.TakeDescriptor();
        if (descriptor < 0)
        {
            dial = null;
            current.Dispose();
            Fail("HTTP/1 origin dial completed without a descriptor.");
            return;
        }

        var leg = originLegFactory!(descriptor);
        dial = null;
        current.Dispose();
        origin = leg;
        UpdateInterest();
    }

    private void FailOriginDial()
    {
        var current = dial;
        if (current is null)
            return;

        var failure = current.Failure;
        dial = null;
        current.Dispose();
        Fail("HTTP/1 origin dial failed: " + failure + ".");
    }

    private void AppendOriginWrite(int streamId, ReadOnlySpan<byte> data)
    {
        if (disposed || State == H2H1InlineLoopState.Failed || data.IsEmpty)
            return;

        if (streamId != activeStreamId)
        {
            Fail("The inline loop skeleton relays a single pinned origin stream.");
            return;
        }

        if (originWriteStart == originWriteEnd)
        {
            originWriteStart = 0;
            originWriteEnd = 0;
        }

        if (originWriteEnd + data.Length > originWrite.Length)
        {
            var pending = originWriteEnd - originWriteStart;
            if (pending > 0)
                Buffer.BlockCopy(originWrite, originWriteStart, originWrite, 0, pending);
            originWriteStart = 0;
            originWriteEnd = pending;
        }

        if (originWriteEnd + data.Length > originWrite.Length)
        {
            Fail("HTTP/1 origin request bytes exceed the 64 KiB inline write buffer.");
            return;
        }

        data.CopyTo(originWrite.AsSpan(originWriteEnd));
        originWriteEnd += data.Length;
        FlushOriginWrite();
    }

    private void FlushOriginWrite()
    {
        var leg = origin;
        if (leg is null)
            return;

        while (originWriteStart < originWriteEnd)
        {
            var status = leg.Write(
                originWrite.AsSpan(originWriteStart, originWriteEnd - originWriteStart),
                out var written);
            if (status == H2H1InlineIoStatus.Progress && written > 0)
            {
                originWriteStart += written;
                continue;
            }

            if (status == H2H1InlineIoStatus.Closed)
            {
                Fail("HTTP/1 origin closed while the request was being written.");
                return;
            }

            return;
        }

        originWriteStart = 0;
        originWriteEnd = 0;
    }

    private void AppendDownstream(ReadOnlySpan<byte> data)
    {
        if (State == H2H1InlineLoopState.Failed || data.IsEmpty)
            return;

        if (downstreamSendStart == downstreamSendEnd)
        {
            downstreamSendStart = 0;
            downstreamSendEnd = 0;
        }

        if (downstreamSendEnd + data.Length > downstreamSend.Length)
        {
            var pending = downstreamSendEnd - downstreamSendStart;
            if (pending > 0)
                Buffer.BlockCopy(downstreamSend, downstreamSendStart, downstreamSend, 0, pending);
            downstreamSendStart = 0;
            downstreamSendEnd = pending;
        }

        if (downstreamSendEnd + data.Length > downstreamSend.Length)
        {
            Fail("HTTP/2 downstream frames exceed the 64 KiB inline send buffer.");
            return;
        }

        data.CopyTo(downstreamSend.AsSpan(downstreamSendEnd));
        downstreamSendEnd += data.Length;
    }

    private void AppendFrame(
        Http2FrameType type,
        Http2FrameFlag flags,
        int streamId,
        ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[Http2WireBufferPool.FrameHeaderBytes];
        Http2FrameHeader.Write(header, payload.Length, type, flags, streamId);
        AppendDownstream(header);
        AppendDownstream(payload);
    }

    private void FlushDownstream()
    {
        while (downstreamSendStart < downstreamSendEnd)
        {
            var status = downstream.WritePlaintext(
                downstreamSend.AsSpan(downstreamSendStart, downstreamSendEnd - downstreamSendStart),
                out var written);
            if (status == H2H1InlineIoStatus.Progress && written > 0)
            {
                downstreamSendStart += written;
                continue;
            }

            if (status == H2H1InlineIoStatus.Closed)
            {
                Fail("Downstream descriptor closed while writing frames.");
                return;
            }

            return;
        }

        downstreamSendStart = 0;
        downstreamSendEnd = 0;
    }

    private void Drive()
    {
        if (State == H2H1InlineLoopState.Failed)
        {
            UpdateInterest();
            return;
        }

        FlushDownstream();
        if (State == H2H1InlineLoopState.Failed)
        {
            UpdateInterest();
            return;
        }

        FlushOriginWrite();
        if (State == H2H1InlineLoopState.Failed)
        {
            UpdateInterest();
            return;
        }

        if (OriginWritePending || OriginDialInFlight || origin is null || !awaitingResponse)
        {
            UpdateInterest();
            return;
        }

        if (State == H2H1InlineLoopState.Open)
            State = H2H1InlineLoopState.ResponseHead;

        switch (State)
        {
            case H2H1InlineLoopState.ResponseHead:
                PumpResponseHead();
                break;
            case H2H1InlineLoopState.ResponseBody:
                PumpResponseBody();
                break;
            case H2H1InlineLoopState.FlowBlocked:
                if (HasSendCredit(activeStreamId))
                {
                    State = H2H1InlineLoopState.ResponseBody;
                    PumpResponseBody();
                }

                break;
        }

        UpdateInterest();
    }

    private void PumpResponseHead()
    {
        while (State == H2H1InlineLoopState.ResponseHead)
        {
            if (DownstreamSendPending)
                return;

            var leg = origin;
            if (leg is null)
            {
                Fail("HTTP/1 origin leg is not pinned for the response head.");
                return;
            }

            var head = H2H1HpackResponseReader.TryParseInline(
                originRead.AsSpan(0, originReadFilled),
                default,
                hpack,
                0,
                hpack.Length);
            if (head.Kind == H2H1HpackResponseReader.InlineKind.Ok)
            {
                if (head.IsInterim)
                {
                    if (!EmitInterimHead(head))
                        return;

                    if (DownstreamSendPending)
                        return;

                    continue;
                }

                HandleResponseHead(head);
                return;
            }

            if (head.Kind is H2H1HpackResponseReader.InlineKind.Error or H2H1HpackResponseReader.InlineKind.Overflow)
            {
                Fail(head.Kind == H2H1HpackResponseReader.InlineKind.Overflow
                    ? "HTTP/1 origin response header block exceeds the inline HPACK buffer."
                    : head.Error ?? "HTTP/1 origin response head was not usable.");
                return;
            }

            if (originReadFilled >= originRead.Length)
            {
                Fail("HTTP/1 origin response header block exceeds the 64 KiB inline buffer.");
                return;
            }

            var status = leg.Read(originRead.AsSpan(originReadFilled), out var read);
            if (status == H2H1InlineIoStatus.Closed)
            {
                Fail("HTTP/1 origin closed before the response header block ended.");
                return;
            }

            if (status == H2H1InlineIoStatus.WouldBlock || read <= 0)
                return;

            originReadFilled += read;
        }
    }

    private bool EmitInterimHead(H2H1HpackResponseReader.InlineHead head)
    {
        if (head.HpackLength + Http2WireBufferPool.FrameHeaderBytes > downstreamSend.Length)
        {
            Fail("HTTP/1 origin interim response header block exceeds the inline send buffer.");
            return false;
        }

        ConsumeOriginBytes(head.Consumed);
        AppendFrame(
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders,
            activeStreamId,
            hpack.AsSpan(0, head.HpackLength));
        FlushDownstream();
        return State != H2H1InlineLoopState.Failed;
    }

    private void HandleResponseHead(H2H1HpackResponseReader.InlineHead head)
    {
        if (head.IsInterim)
        {
            Fail("Interim HTTP/1 responses must be framed before the final response head.");
            return;
        }

        closeOriginAfterResponse = head.ConnectionClose;
        var noBody = connectionState.IsHeadRequest(activeStreamId)
            || head.StatusCode == 204
            || head.StatusCode == 304;
        if (noBody)
        {
            if (head.HpackLength + Http2WireBufferPool.FrameHeaderBytes > downstreamSend.Length)
            {
                Fail("HTTP/1 origin response header block exceeds the inline send buffer.");
                return;
            }

            ConsumeOriginBytes(head.Consumed);
            AppendFrame(
                Http2FrameType.Headers,
                Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
                activeStreamId,
                hpack.AsSpan(0, head.HpackLength));
            FlushDownstream();
            if (State != H2H1InlineLoopState.Failed)
                CompleteStream();
            return;
        }

        if (!head.IsChunked && head.ContentLength < 0)
        {
            Fail("Only Content-Length or chunked origin responses are relayed by this inline loop.");
            return;
        }

        if (head.HpackLength + Http2WireBufferPool.FrameHeaderBytes > downstreamSend.Length)
        {
            Fail("HTTP/1 origin response header block exceeds the inline send buffer.");
            return;
        }

        responseContentLength = head.IsChunked ? 0 : head.ContentLength;
        responseBodyEmitted = 0;
        responseChunked = head.IsChunked;
        chunkPhase = H2H1InlineChunkPhase.SizeLine;
        chunkRemaining = 0;
        ConsumeOriginBytes(head.Consumed);

        var endStream = !responseChunked && responseContentLength == 0;
        var flags = endStream
            ? Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream
            : Http2FrameFlag.EndHeaders;
        AppendFrame(Http2FrameType.Headers, flags, activeStreamId, hpack.AsSpan(0, head.HpackLength));
        FlushDownstream();
        if (State == H2H1InlineLoopState.Failed)
            return;

        if (endStream)
        {
            CompleteStream();
            return;
        }

        State = H2H1InlineLoopState.ResponseBody;
        if (!DownstreamSendPending)
            PumpResponseBody();
    }

    private void ConsumeOriginBytes(int count)
    {
        if (count <= 0)
            return;

        if (count > originReadFilled)
            count = originReadFilled;
        var remaining = originReadFilled - count;
        if (remaining > 0)
            Buffer.BlockCopy(originRead, count, originRead, 0, remaining);
        originReadFilled = remaining;
    }

    private void PumpResponseBody()
    {
        if (responseChunked)
            PumpChunkedResponseBody();
        else
            PumpContentLengthResponseBody();
    }

    private void PumpContentLengthResponseBody()
    {
        while (State == H2H1InlineLoopState.ResponseBody)
        {
            if (DownstreamSendPending)
                return;

            var remainingBody = responseContentLength - responseBodyEmitted;
            if (remainingBody <= 0)
            {
                CompleteStream();
                return;
            }

            if (originReadFilled == 0)
            {
                if (!HasSendCredit(activeStreamId))
                {
                    State = H2H1InlineLoopState.FlowBlocked;
                    return;
                }

                var leg = origin;
                if (leg is null)
                {
                    Fail("HTTP/1 origin leg is not pinned for the response body.");
                    return;
                }

                var status = leg.Read(originRead, out var read);
                if (status == H2H1InlineIoStatus.Closed)
                {
                    Fail("HTTP/1 origin closed before the response body completed.");
                    return;
                }

                if (status == H2H1InlineIoStatus.WouldBlock || read <= 0)
                    return;

                originReadFilled = read;
            }

            var want = (int)Math.Min(
                Math.Min(originReadFilled, remainingBody),
                Http2WireBufferPool.MaxDataPayloadBytes);
            var reserved = connectionState.Flow.TryReservePartial(activeStreamId, want);
            if (reserved <= 0)
            {
                State = H2H1InlineLoopState.FlowBlocked;
                return;
            }

            var endStream = reserved == remainingBody;
            var flags = endStream ? Http2FrameFlag.EndStream : (Http2FrameFlag)0;
            AppendFrame(Http2FrameType.Data, flags, activeStreamId, originRead.AsSpan(0, reserved));
            if (State == H2H1InlineLoopState.Failed)
                return;

            ConsumeOriginBytes(reserved);
            responseBodyEmitted += reserved;
            FlushDownstream();
            if (State == H2H1InlineLoopState.Failed)
                return;

            if (endStream)
            {
                CompleteStream();
                return;
            }
        }
    }

    private void PumpChunkedResponseBody()
    {
        var leg = origin;
        if (leg is null)
        {
            Fail("HTTP/1 origin leg is not pinned for the response body.");
            return;
        }

        while (State == H2H1InlineLoopState.ResponseBody)
        {
            if (DownstreamSendPending)
                return;

            switch (chunkPhase)
            {
                case H2H1InlineChunkPhase.SizeLine:
                {
                    var window = originRead.AsSpan(0, originReadFilled);
                    var lineEnd = window.IndexOf((byte)'\n');
                    if (lineEnd < 0)
                    {
                        if (!EnsureChunkedRead(leg))
                            return;

                        continue;
                    }

                    if (lineEnd == 0 || window[lineEnd - 1] != (byte)'\r')
                    {
                        Fail("HTTP/1 origin chunk-size line was not CRLF terminated.");
                        return;
                    }

                    if (!TryParseChunkSize(window.Slice(0, lineEnd - 1), out var size))
                    {
                        Fail("HTTP/1 origin chunk-size line was not a valid hexadecimal size.");
                        return;
                    }

                    ConsumeOriginBytes(lineEnd + 1);
                    if (size == 0)
                    {
                        chunkPhase = H2H1InlineChunkPhase.Trailers;
                        continue;
                    }

                    chunkRemaining = size;
                    chunkPhase = H2H1InlineChunkPhase.Data;
                    continue;
                }

                case H2H1InlineChunkPhase.Data:
                {
                    if (chunkRemaining <= 0)
                    {
                        chunkPhase = H2H1InlineChunkPhase.DataCrlf;
                        continue;
                    }

                    if (originReadFilled == 0)
                    {
                        if (!EnsureChunkedRead(leg))
                            return;

                        continue;
                    }

                    var want = (int)Math.Min(
                        Math.Min(originReadFilled, chunkRemaining),
                        Http2WireBufferPool.MaxDataPayloadBytes);
                    var reserved = connectionState.Flow.TryReservePartial(activeStreamId, want);
                    if (reserved <= 0)
                    {
                        State = H2H1InlineLoopState.FlowBlocked;
                        return;
                    }

                    AppendFrame(Http2FrameType.Data, (Http2FrameFlag)0, activeStreamId, originRead.AsSpan(0, reserved));
                    if (State == H2H1InlineLoopState.Failed)
                        return;

                    ConsumeOriginBytes(reserved);
                    chunkRemaining -= reserved;
                    responseBodyEmitted += reserved;
                    FlushDownstream();
                    if (State == H2H1InlineLoopState.Failed)
                        return;

                    continue;
                }

                case H2H1InlineChunkPhase.DataCrlf:
                {
                    if (originReadFilled < 2)
                    {
                        if (!EnsureChunkedRead(leg))
                            return;

                        continue;
                    }

                    if (originRead[0] != (byte)'\r' || originRead[1] != (byte)'\n')
                    {
                        Fail("HTTP/1 origin chunk data was not CRLF terminated.");
                        return;
                    }

                    ConsumeOriginBytes(2);
                    chunkPhase = H2H1InlineChunkPhase.SizeLine;
                    continue;
                }

                case H2H1InlineChunkPhase.Trailers:
                {
                    var trailerLength = FindTrailerTerminator(originRead.AsSpan(0, originReadFilled));
                    if (trailerLength < 0)
                    {
                        if (!EnsureChunkedRead(leg))
                            return;

                        continue;
                    }

                    if (!EmitResponseTrailers(originRead.AsSpan(0, trailerLength)))
                        return;

                    ConsumeOriginBytes(trailerLength);
                    CompleteStream();
                    return;
                }
            }
        }
    }

    private bool EnsureChunkedRead(IH2H1InlineOriginLeg leg)
    {
        if (!HasSendCredit(activeStreamId))
        {
            State = H2H1InlineLoopState.FlowBlocked;
            return false;
        }

        if (originReadFilled >= originRead.Length)
        {
            Fail("HTTP/1 origin chunked response framing exceeds the 64 KiB inline buffer.");
            return false;
        }

        var status = leg.Read(
            originRead.AsSpan(originReadFilled, originRead.Length - originReadFilled),
            out var read);
        if (status == H2H1InlineIoStatus.Closed)
        {
            Fail("HTTP/1 origin closed before the chunked response completed.");
            return false;
        }

        if (status == H2H1InlineIoStatus.WouldBlock || read <= 0)
            return false;

        originReadFilled += read;
        return true;
    }

    private static bool TryParseChunkSize(ReadOnlySpan<byte> line, out long size)
    {
        size = 0;
        var end = line.IndexOf((byte)';');
        if (end >= 0)
            line = line.Slice(0, end);
        line = TrimAsciiSpace(line);
        if (line.IsEmpty)
            return false;

        long value = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            int digit;
            if (c >= (byte)'0' && c <= (byte)'9')
                digit = c - (byte)'0';
            else if (c >= (byte)'a' && c <= (byte)'f')
                digit = c - (byte)'a' + 10;
            else if (c >= (byte)'A' && c <= (byte)'F')
                digit = c - (byte)'A' + 10;
            else
                return false;

            if (value > (long.MaxValue - digit) >> 4)
                return false;
            value = (value << 4) | (long)digit;
        }

        size = value;
        return true;
    }

    private static ReadOnlySpan<byte> TrimAsciiSpace(ReadOnlySpan<byte> value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && value[start] is (byte)' ' or (byte)'\t')
            start++;
        while (end > start && value[end - 1] is (byte)' ' or (byte)'\t')
            end--;
        return value.Slice(start, end - start);
    }

    private static int FindTrailerTerminator(ReadOnlySpan<byte> window)
    {
        if (window.Length >= 2 && window[0] == (byte)'\r' && window[1] == (byte)'\n')
            return 2;

        if (window.Length < 4)
            return -1;

        var scan = window.Slice(0, window.Length - 3);
        for (var i = 0; i < scan.Length; i++)
        {
            if (window[i] == (byte)'\r'
                && window[i + 1] == (byte)'\n'
                && window[i + 2] == (byte)'\r'
                && window[i + 3] == (byte)'\n')
            {
                return i + 4;
            }
        }

        return -1;
    }

    private bool EmitResponseTrailers(ReadOnlySpan<byte> trailerBlock)
    {
        var position = 0;
        var hpackLength = 0;
        var hasTrailer = false;
        Span<byte> lowerName = stackalloc byte[256];
        while (position < trailerBlock.Length)
        {
            var lineEnd = trailerBlock.Slice(position).IndexOf((byte)'\n');
            if (lineEnd < 0)
                break;

            var line = trailerBlock.Slice(position, lineEnd);
            position += lineEnd + 1;
            if (line.Length > 0 && line[line.Length - 1] == (byte)'\r')
                line = line.Slice(0, line.Length - 1);
            if (line.IsEmpty)
                continue;

            var colon = line.IndexOf((byte)':');
            if (colon <= 0)
            {
                Fail("HTTP/1 origin chunked trailer line had no header name.");
                return false;
            }

            var name = TrimAsciiSpace(line.Slice(0, colon));
            var value = TrimAsciiSpace(line.Slice(colon + 1));
            if (name.Length > 256)
            {
                Fail("HTTP/1 origin chunked trailer header name exceeds the inline limit.");
                return false;
            }

            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                lowerName[i] = c >= (byte)'A' && c <= (byte)'Z' ? (byte)(c + 32) : c;
            }

            var normalizedName = lowerName.Slice(0, name.Length);
            if (!IsValidTrailerName(normalizedName) || !IsValidTrailerValue(value))
            {
                Fail("HTTP/1 origin chunked trailer line was not a valid HTTP/2 header field.");
                return false;
            }

            if (!TryAppendHpackLiteral(normalizedName, value, ref hpackLength))
                return false;
            hasTrailer = true;
        }

        if (!hasTrailer)
        {
            AppendFrame(Http2FrameType.Data, Http2FrameFlag.EndStream, activeStreamId, ReadOnlySpan<byte>.Empty);
            if (State == H2H1InlineLoopState.Failed)
                return false;

            FlushDownstream();
            return State != H2H1InlineLoopState.Failed;
        }

        if (hpackLength + Http2WireBufferPool.FrameHeaderBytes > downstreamSend.Length)
        {
            Fail("HTTP/1 origin response trailers exceed the inline send buffer.");
            return false;
        }

        Span<byte> header = stackalloc byte[Http2WireBufferPool.FrameHeaderBytes];
        Http2FrameHeader.Write(
            header,
            hpackLength,
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            activeStreamId);
        AppendDownstream(header);
        AppendDownstream(hpack.AsSpan(0, hpackLength));
        if (State == H2H1InlineLoopState.Failed)
            return false;

        FlushDownstream();
        return State != H2H1InlineLoopState.Failed;
    }

    private bool TryAppendHpackLiteral(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, ref int hpackLength)
    {
        var needed = 1 + HpackStringLength(name.Length) + name.Length
            + HpackStringLength(value.Length) + value.Length;
        if (hpackLength < 0 || hpackLength + needed > hpack.Length)
        {
            Fail("HTTP/1 origin response trailers exceed the inline HPACK buffer.");
            return false;
        }

        hpack[hpackLength++] = 0x00;
        WriteHpackString(name, ref hpackLength);
        WriteHpackString(value, ref hpackLength);
        return true;
    }

    private void WriteHpackString(ReadOnlySpan<byte> value, ref int position)
    {
        var length = value.Length;
        if (length < 127)
        {
            hpack[position++] = (byte)length;
        }
        else
        {
            hpack[position++] = (byte)(127 + 0x80);
            var remaining = length - 127;
            while (remaining >= 128)
            {
                hpack[position++] = (byte)((remaining & 0x7f) + 0x80);
                remaining >>= 7;
            }

            hpack[position++] = (byte)remaining;
        }

        value.CopyTo(hpack.AsSpan(position));
        position += value.Length;
    }

    private static int HpackStringLength(int length)
    {
        if (length < 127)
            return 1;

        var bytes = 1;
        var remaining = length - 127;
        while (remaining >= 128)
        {
            bytes++;
            remaining >>= 7;
        }

        return bytes + 1;
    }

    private static bool IsValidTrailerName(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty)
            return false;

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c >= (byte)'A' && c <= (byte)'Z')
                return false;
            if (!IsHeaderTokenByte(c))
                return false;
        }

        return true;
    }

    private static bool IsValidTrailerValue(ReadOnlySpan<byte> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == (byte)'\r' || c == (byte)'\n' || c == 0)
                return false;
        }

        return true;
    }

    private static bool IsHeaderTokenByte(byte c) =>
        (c >= (byte)'0' && c <= (byte)'9')
        || (c >= (byte)'a' && c <= (byte)'z')
        || (c >= (byte)'A' && c <= (byte)'Z')
        || c is (byte)'!' or (byte)'#' or (byte)'$' or (byte)'%' or (byte)'&' or (byte)'\''
            or (byte)'*' or (byte)'+' or (byte)'-' or (byte)'.' or (byte)'^' or (byte)'_'
            or (byte)'`' or (byte)'|' or (byte)'~';

    private bool HasSendCredit(int streamId) =>
        connectionState.Flow.StreamWindow(streamId) > 0 && connectionState.Flow.ConnectionWindow > 0;

    private void CompleteStream()
    {
        if (closeOriginAfterResponse)
        {
            var leg = origin;
            origin = null;
            leg?.Close();
        }

        if (activeStreamId != 0)
            connectionState.ReleaseStream(activeStreamId);
        State = H2H1InlineLoopState.Completed;
    }

    private void Fail(string reason)
    {
        if (State == H2H1InlineLoopState.Failed)
            return;

        State = H2H1InlineLoopState.Failed;
        FailureReason = reason;
        UpdateInterest();
    }

    private void UpdateInterest()
    {
        if (disposed || State == H2H1InlineLoopState.Failed)
        {
            Interest = H2H1InlineInterest.None;
            return;
        }

        var bits = H2H1InlineInterest.DownstreamRead;
        if (DownstreamSendPending)
            bits |= H2H1InlineInterest.DownstreamWrite;
        if (OriginWritePending || OriginDialInFlight)
            bits |= H2H1InlineInterest.OriginWrite;

        if (!OriginWritePending && !OriginDialInFlight && !DownstreamSendPending && origin is not null)
        {
            if (State == H2H1InlineLoopState.ResponseHead)
                bits |= H2H1InlineInterest.OriginRead;
            else if (State == H2H1InlineLoopState.ResponseBody
                && (originReadFilled == 0 || responseChunked)
                && originReadFilled < originRead.Length)
                bits |= H2H1InlineInterest.OriginRead;
        }

        Interest = bits;
    }

    private bool DownstreamSendPending => downstreamSendStart < downstreamSendEnd;

    private bool OriginWritePending => originWriteStart < originWriteEnd;

    private bool OriginDialInFlight =>
        dial is not null && dial.Status == H2H1InlineDialStatus.Dialing;

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        Interest = H2H1InlineInterest.None;
        var pendingDial = dial;
        dial = null;
        pendingDial?.Dispose();
        var leg = origin;
        origin = null;
        leg?.Close();
        downstream.Close();
        connectionState.Dispose();
        Http2WireBufferPool.Shared.Return(downstreamPlaintext);
        Http2WireBufferPool.Shared.Return(downstreamSend);
        Http2WireBufferPool.Shared.Return(originWrite);
        Http2WireBufferPool.Shared.Return(originRead);
        Http2WireBufferPool.Shared.Return(hpack);
    }
}
