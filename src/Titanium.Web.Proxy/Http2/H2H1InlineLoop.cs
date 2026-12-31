using System;
using System.Collections.Generic;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Network;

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

/// <summary>Per-descriptor origin interest bits the shard applies to one live origin descriptor.</summary>
internal readonly struct H2H1InlineOriginInterest
{
    internal H2H1InlineOriginInterest(int descriptor, bool read, bool write)
    {
        Descriptor = descriptor;
        Read = read;
        Write = write;
    }

    internal int Descriptor { get; }

    internal bool Read { get; }

    internal bool Write { get; }
}

/// <summary>Lifecycle state of one stream relayed by the inline H2→H1c loop.</summary>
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
///     Loop-affine non-blocking state machine for one admitted H2→H1c connection. It owns a detached downstream
///     TLS/H2 leg and one pinned or dialed h1c origin leg per concurrent stream, feeds decrypted client plaintext
///     through <see cref="H2H1InlineConnectionState" />, stages each stream's origin request bytes through the
///     Slice 3 request-body machine's origin sink, parses each stream's coalesced Content-Length origin response
///     head with <see cref="H2H1HpackResponseReader.TryParseInline" />, and frames HEADERS plus DATA inline. There
///     is no await, no <see cref="System.Threading.Tasks.Task" />, no <c>System.IO.Pipelines</c>, and no lock:
///     every wait is an <see cref="H2H1InlineInterest" /> bit and every resume is a re-entry from an event. All
///     buffers are rented from <see cref="Http2WireBufferPool" /> at no more than 65,536 bytes (small object
///     heap, zero large object heap). Concurrent streams each own an independent origin dial or pinned origin and
///     are drained round-robin so one flow-blocked stream never starves a sibling.
/// </summary>
internal sealed class H2H1InlineLoop : IH2H1InlineControlSink, IDisposable
{
    private const int BufferBytes = H2H1InlineConnectionState.BufferBytes;
    private const int PlaintextBytes = 16_384;
    private const int HpackBytes = 16_384;
    private const int DefaultMaxConcurrentStreams = 128;
    private const int DownstreamHeaderReserveBytes =
        Http2WireBufferPool.FullFrameBufferSize + Http2WireBufferPool.FrameHeaderBytes;
    private const int MaxStagedDataBytes = BufferBytes - DownstreamHeaderReserveBytes;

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
        private readonly StreamState stream;

        internal StreamOriginSink(H2H1InlineLoop owner, StreamState stream)
        {
            this.owner = owner;
            this.stream = stream;
        }

        public void Write(ReadOnlySpan<byte> data) => owner.AppendOriginWrite(stream, data);
    }

    private sealed class StreamState
    {
        internal StreamState(H2H1InlineLoop owner, int streamId)
        {
            StreamId = streamId;
            Sink = new StreamOriginSink(owner, this);
            OriginWrite = Http2WireBufferPool.Shared.Rent(BufferBytes);
            OriginRead = Http2WireBufferPool.Shared.Rent(BufferBytes);
        }

        internal int StreamId { get; }

        internal StreamOriginSink Sink { get; }

        internal IH2H1InlineOriginLeg? Origin;

        internal int OriginDescriptor = -1;

        internal H2H1InlineOriginDial? Dial;

        internal byte[]? OriginWrite;

        internal byte[]? OriginRead;

        internal int OriginWriteStart;

        internal int OriginWriteEnd;

        internal int OriginReadFilled;

        internal H2H1InlineLoopState State = H2H1InlineLoopState.Open;

        internal long ResponseContentLength;

        internal long ResponseBodyEmitted;

        internal bool ResponseChunked;

        internal H2H1InlineChunkPhase ChunkPhase;

        internal long ChunkRemaining;

        internal bool AwaitingResponse;

        internal bool CloseOriginAfterResponse;

        internal bool FromPinnedOrigin;

        internal bool OriginReleased;

        internal bool FromPooledTls;

        internal bool RetriedOriginTls;

        internal bool PooledTlsPristine;

        internal H2H1InlineOriginWaiter? OriginWaiter;

        internal bool OriginLiveHeld;

        internal int PendingOriginTlsDial;

        internal void ReleaseBuffers()
        {
            var write = OriginWrite;
            OriginWrite = null;
            if (write is not null)
                Http2WireBufferPool.Shared.Return(write);

            var read = OriginRead;
            OriginRead = null;
            if (read is not null)
                Http2WireBufferPool.Shared.Return(read);
        }
    }

    private enum H2H1InlineChunkPhase
    {
        SizeLine = 0,
        Data = 1,
        DataCrlf = 2,
        Trailers = 3
    }

    private readonly IH2H1InlineDownstreamLeg downstream;
    private readonly IH2H1InlineOriginDialOps? dialOps;
    private readonly Func<int, IH2H1InlineOriginLeg>? originLegFactory;
    private readonly byte[] originAddress;
    private readonly H2H1InlineOriginPool? originPool;
    private readonly H2H1InlineOriginKey originKey;
    private readonly bool originTls;
    private readonly Func<int, Action<H2H1InlineOriginTlsDialResult>, bool>? startOriginTlsDial;
    private readonly Func<int, H1InlineOriginTlsHandoff, IH2H1InlineOriginLeg>? originTlsLegFactory;
    private readonly Action<int>? closeDescriptor;
    private readonly int connectTimeoutMilliseconds;
    private readonly Func<long> nowMilliseconds;
    private readonly H2H1InlineConnectionState connectionState;
    private readonly bool pinnedMode;
    private IH2H1InlineOriginLeg? pinnedOrigin;
    private readonly List<StreamState> streams = new();
    private readonly byte[] downstreamPlaintext;
    private readonly byte[] downstreamSend;
    private readonly byte[] hpack;
    private int downstreamSendStart;
    private int downstreamSendEnd;
    private bool downstreamWriteBlocked;
    private int roundRobinCursor;
    private int lastStreamId;
    private int nextOriginTlsRequestId;
    private bool sawStream;
    private bool connectionFailed;
    private string? connectionFailureReason;
    private H2H1InlineLoopState lastTerminalState = H2H1InlineLoopState.Open;
    private string? lastStreamFailureReason;
    private bool disposed;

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
            maxConcurrentStreams,
            null,
            false,
            null,
            null,
            null)
    {
    }

    internal H2H1InlineLoop(
        IH2H1InlineDownstreamLeg downstream,
        IH2H1InlineOriginDialOps dialOps,
        ReadOnlySpan<byte> originAddress,
        Func<int, IH2H1InlineOriginLeg> originLegFactory,
        int connectTimeoutMilliseconds,
        Func<long>? nowMilliseconds = null,
        int maxConcurrentStreams = DefaultMaxConcurrentStreams,
        H2H1InlineOriginPool? originPool = null,
        bool originTls = false,
        Func<int, Action<H2H1InlineOriginTlsDialResult>, bool>? startOriginTlsDial = null,
        Func<int, H1InlineOriginTlsHandoff, IH2H1InlineOriginLeg>? originTlsLegFactory = null,
        Action<int>? closeDescriptor = null)
        : this(
            downstream,
            null,
            dialOps ?? throw new ArgumentNullException(nameof(dialOps)),
            originLegFactory ?? throw new ArgumentNullException(nameof(originLegFactory)),
            originAddress.ToArray(),
            connectTimeoutMilliseconds,
            nowMilliseconds ?? ReadClock,
            maxConcurrentStreams,
            originPool,
            originTls,
            startOriginTlsDial,
            originTlsLegFactory,
            closeDescriptor)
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
        int maxConcurrentStreams,
        H2H1InlineOriginPool? originPool,
        bool originTls,
        Func<int, Action<H2H1InlineOriginTlsDialResult>, bool>? startOriginTlsDial,
        Func<int, H1InlineOriginTlsHandoff, IH2H1InlineOriginLeg>? originTlsLegFactory,
        Action<int>? closeDescriptor)
    {
        this.downstream = downstream ?? throw new ArgumentNullException(nameof(downstream));
        this.pinnedOrigin = pinnedOrigin;
        pinnedMode = pinnedOrigin is not null;
        this.dialOps = dialOps;
        this.originLegFactory = originLegFactory;
        this.originAddress = originAddress;
        this.originPool = originPool;
        this.originTls = originTls;
        this.startOriginTlsDial = startOriginTlsDial;
        this.originTlsLegFactory = originTlsLegFactory;
        this.closeDescriptor = closeDescriptor;
        originKey = originPool is null ? default : H2H1InlineOriginKey.FromSockAddrIn(originAddress);
        this.connectTimeoutMilliseconds = connectTimeoutMilliseconds;
        this.nowMilliseconds = nowMilliseconds;
        connectionState = new H2H1InlineConnectionState(
            this,
            maxConcurrentStreams,
            BufferBytes,
            CreateOriginSink,
            OnConnectionStreamTeardown);
        downstreamPlaintext = Http2WireBufferPool.Shared.Rent(PlaintextBytes);
        downstreamSend = Http2WireBufferPool.Shared.Rent(BufferBytes);
        hpack = Http2WireBufferPool.Shared.Rent(HpackBytes);
        UpdateInterest();
    }

    private static long ReadClock() => Environment.TickCount64;

    /// <summary>Descriptor interest bits the owning reactor must register right now.</summary>
    internal H2H1InlineInterest Interest { get; private set; }

    /// <summary>Current lifecycle state of the connection loop; the first active stream's state while streams remain.</summary>
    internal H2H1InlineLoopState State
    {
        get
        {
            if (connectionFailed)
                return H2H1InlineLoopState.Failed;
            if (streams.Count > 0)
                return streams[0].State;
            if (!sawStream)
                return H2H1InlineLoopState.Open;
            return lastTerminalState;
        }
    }

    /// <summary>Human-readable cause when <see cref="State" /> is <see cref="H2H1InlineLoopState.Failed" />.</summary>
    internal string? FailureReason => connectionFailureReason ?? lastStreamFailureReason;

    /// <summary>Stream id of the first active exchange, or the last seen stream id before any request HEADERS.</summary>
    internal int ActiveStreamId => streams.Count > 0 ? streams[0].StreamId : lastStreamId;

    /// <summary>Non-blocking downstream send-credit ledger owned by the connection state.</summary>
    internal H2H1InlineFlow Flow => connectionState.Flow;

    /// <summary>In-flight origin dial owned by the loop, or null when no dial is connecting.</summary>
    internal H2H1InlineOriginDial? OriginDial
    {
        get
        {
            for (var i = 0; i < streams.Count; i++)
            {
                var candidate = streams[i].Dial;
                if (candidate is not null)
                    return candidate;
            }

            return null;
        }
    }

    private bool IsDead =>
        disposed || connectionFailed || (streams.Count == 0 && sawStream && lastTerminalState == H2H1InlineLoopState.Failed);

    /// <summary>Reactor event: the downstream descriptor is readable (EPOLLIN).</summary>
    internal void OnDownstreamReadable()
    {
        if (IsDead)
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

                if (IsDead)
                    return;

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
        if (IsDead)
            return;

        FlushDownstream();
        Drive();
    }

    /// <summary>
    ///     Fills <paramref name="destination" /> with the epoll interest of every live origin descriptor owned by
    ///     this connection, so the shard updates or clears each descriptor rather than only the latest one.
    /// </summary>
    internal void CollectOriginInterests(List<H2H1InlineOriginInterest> destination)
    {
        destination.Clear();
        for (var i = 0; i < streams.Count; i++)
        {
            var s = streams[i];
            if (s.Origin is null || s.Dial is not null || s.OriginDescriptor < 0)
                continue;

            var write = s.OriginWriteStart < s.OriginWriteEnd;
            var read = false;
            var buffer = s.OriginRead;
            if (!DownstreamSendPending
                && s.OriginWriteStart >= s.OriginWriteEnd
                && s.AwaitingResponse
                && buffer is not null)
            {
                if (s.State == H2H1InlineLoopState.ResponseHead)
                    read = true;
                else if (s.State == H2H1InlineLoopState.ResponseBody
                    && (s.OriginReadFilled == 0 || s.ResponseChunked)
                    && s.OriginReadFilled < buffer.Length)
                    read = true;
            }

            destination.Add(new H2H1InlineOriginInterest(s.OriginDescriptor, read, write));
        }
    }

    /// <summary>Fills <paramref name="destination" /> with every live in-flight origin dial descriptor.</summary>
    internal void CollectDialDescriptors(List<int> destination)
    {
        destination.Clear();
        for (var i = 0; i < streams.Count; i++)
        {
            var dial = streams[i].Dial;
            if (dial is not null && dial.Descriptor >= 0)
                destination.Add(dial.Descriptor);
        }
    }

    /// <summary>Reactor event: a pinned or dialed origin descriptor is readable (EPOLLIN).</summary>
    internal void OnOriginReadable()
    {
        if (IsDead)
            return;

        Drive();
    }

    /// <summary>
    ///     Reactor event: an origin descriptor is writable (EPOLLOUT). Completes every in-flight origin dial first,
    ///     then drains staged request bytes through the connected legs.
    /// </summary>
    internal void OnOriginWritable()
    {
        if (IsDead)
            return;

        var turns = streams.Count;
        for (var n = 0; n < turns && n < streams.Count; n++)
        {
            var s = streams[n];
            if (s.Dial is null)
                continue;

            var status = s.Dial.Status == H2H1InlineDialStatus.Dialing
                ? s.Dial.OnWritable()
                : s.Dial.Status;
            if (status == H2H1InlineDialStatus.Failed)
            {
                FailOriginDial(s);
                continue;
            }

            if (status == H2H1InlineDialStatus.Connected)
                AdoptConnectedOriginDial(s);
        }

        if (IsDead)
            return;

        FlushAllOriginWrites();
        Drive();
    }

    /// <summary>
    ///     Reactor timeout tick: fails any stream whose in-flight origin dial connect deadline has expired.
    ///     Returns true only when this call expired at least one dial.
    /// </summary>
    internal bool CheckOriginDialDeadline(long nowMilliseconds)
    {
        if (IsDead)
            return false;

        var expired = false;
        var turns = streams.Count;
        for (var i = 0; i < turns && i < streams.Count;)
        {
            var s = streams[i];
            if (s.Dial is null)
            {
                i++;
                continue;
            }

            if (!s.Dial.CheckDeadline(nowMilliseconds))
            {
                i++;
                continue;
            }

            FailOriginDial(s);
            expired = true;
        }

        return expired;
    }

    public void WriteControlFrame(ReadOnlySpan<byte> frame)
    {
        if (IsDead || frame.IsEmpty)
            return;

        AppendDownstream(frame);
        FlushDownstream();
    }

    private IH2H1InlineOriginSink CreateOriginSink(int streamId)
    {
        if (IsDead)
            return NoopOriginSink.Instance;

        var existing = FindStream(streamId);
        if (existing is not null)
            return existing.Sink;

        var s = new StreamState(this, streamId);
        streams.Add(s);
        lastStreamId = streamId;
        sawStream = true;
        lastTerminalState = H2H1InlineLoopState.Open;

        if (!EnsureOriginReady(s))
            return NoopOriginSink.Instance;

        s.AwaitingResponse = true;
        return s.Sink;
    }

    private bool EnsureOriginReady(StreamState s)
    {
        if (pinnedMode)
        {
            if (pinnedOrigin is not null)
            {
                s.Origin = pinnedOrigin;
                pinnedOrigin = null;
                s.FromPinnedOrigin = true;
                return true;
            }

            FailStream(s, "The inline loop skeleton relays a single pinned origin stream.");
            return false;
        }

        if (s.Origin is not null)
            return true;

        if (originTls)
            return EnsureTlsOriginReady(s);

        if (s.Dial is null)
        {
            if (dialOps is null || originLegFactory is null)
            {
                Fail("No origin leg or origin dial is configured for this inline loop.");
                return false;
            }

            if (originPool is not null)
            {
                H2H1InlineOriginWaiter? waiter = null;
                waiter = new H2H1InlineOriginWaiter(
                    originKey,
                    tls: false,
                    (descriptor, _) => OnPoolOriginReady(s, waiter!, tls: false, descriptor, null));
                var acquire = originPool.TryAcquire(originKey, tls: false, waiter, out var pooled, out _);
                if (acquire == H2H1InlineOriginAcquireStatus.Rented)
                {
                    s.Origin = originLegFactory(pooled);
                    s.OriginDescriptor = pooled;
                    s.OriginLiveHeld = true;
                    return true;
                }

                if (acquire == H2H1InlineOriginAcquireStatus.Dial)
                {
                    s.OriginLiveHeld = true;
                    return StartPlainOriginDial(s);
                }

                if (acquire == H2H1InlineOriginAcquireStatus.Disposed)
                {
                    FailStream(s, "The origin pool is disposed.");
                    return false;
                }

                s.OriginWaiter = waiter;
                return true;
            }

            return StartPlainOriginDial(s);
        }

        if (s.Dial.Status == H2H1InlineDialStatus.NotStarted)
        {
            var status = s.Dial.Start(originAddress, nowMilliseconds());
            if (status == H2H1InlineDialStatus.Failed)
            {
                FailOriginDial(s);
                return false;
            }

            if (status == H2H1InlineDialStatus.Connected)
            {
                AdoptConnectedOriginDial(s);
                return s.Origin is not null && !connectionFailed && FindStream(s.StreamId) is not null;
            }
        }
        else if (s.Dial.Status == H2H1InlineDialStatus.Failed)
        {
            FailOriginDial(s);
            return false;
        }
        else if (s.Dial.Status == H2H1InlineDialStatus.Connected)
        {
            AdoptConnectedOriginDial(s);
            return s.Origin is not null && !connectionFailed && FindStream(s.StreamId) is not null;
        }

        UpdateInterest();
        return true;
    }

    private bool StartPlainOriginDial(StreamState s)
    {
        if (dialOps is null || originLegFactory is null)
        {
            Fail("No origin leg or origin dial is configured for this inline loop.");
            return false;
        }

        s.Dial = new H2H1InlineOriginDial(dialOps, connectTimeoutMilliseconds);
        var status = s.Dial.Start(originAddress, nowMilliseconds());
        if (status == H2H1InlineDialStatus.Failed)
        {
            FailOriginDial(s);
            return false;
        }

        if (status == H2H1InlineDialStatus.Connected)
        {
            AdoptConnectedOriginDial(s);
            return s.Origin is not null && !connectionFailed && FindStream(s.StreamId) is not null;
        }

        UpdateInterest();
        return true;
    }

    private bool EnsureTlsOriginReady(StreamState s)
    {
        if (s.Origin is not null)
            return true;

        if (s.PendingOriginTlsDial != 0)
            return true;

        if (originPool is not null)
        {
            H2H1InlineOriginWaiter? waiter = null;
            waiter = new H2H1InlineOriginWaiter(
                originKey,
                tls: true,
                (descriptor, leg) => OnPoolOriginReady(s, waiter!, tls: true, descriptor, leg));
            var acquire = originPool.TryAcquire(originKey, tls: true, waiter, out var pooled, out var pooledLeg);
            if (acquire == H2H1InlineOriginAcquireStatus.Rented && pooledLeg is not null)
            {
                s.Origin = pooledLeg;
                s.OriginDescriptor = pooled;
                s.FromPooledTls = true;
                s.PooledTlsPristine = true;
                s.OriginLiveHeld = true;
                return true;
            }

            if (acquire == H2H1InlineOriginAcquireStatus.Rented)
            {
                if (closeDescriptor is not null)
                    closeDescriptor(pooled);
                originPool.ReleaseLive(originKey);
                FailStream(s, "Pooled HTTP/1 TLS origin leg was missing.");
                return false;
            }

            if (acquire == H2H1InlineOriginAcquireStatus.Dial)
            {
                s.OriginLiveHeld = true;
                return StartTlsOriginDial(s);
            }

            if (acquire == H2H1InlineOriginAcquireStatus.Disposed)
            {
                FailStream(s, "The origin pool is disposed.");
                return false;
            }

            s.OriginWaiter = waiter;
            return true;
        }

        return StartTlsOriginDial(s);
    }

    private bool StartTlsOriginDial(StreamState s)
    {
        if (startOriginTlsDial is null)
        {
            Fail("No origin TLS dialer is configured for this inline loop.");
            return false;
        }

        var requestId = ++nextOriginTlsRequestId;
        if (requestId <= 0)
            requestId = ++nextOriginTlsRequestId;
        s.PendingOriginTlsDial = requestId;
        if (!startOriginTlsDial(requestId, result => OnOriginTlsDialCompleted(requestId, result)))
        {
            s.PendingOriginTlsDial = 0;
            FailStream(s, "HTTP/1 TLS origin dial could not be started.");
            return false;
        }

        return true;
    }

    private void OnPoolOriginReady(
        StreamState s,
        H2H1InlineOriginWaiter waiter,
        bool tls,
        int descriptor,
        IH2H1InlineOriginLeg? leg)
    {
        if (disposed
            || s.OriginWaiter is null
            || !ReferenceEquals(s.OriginWaiter, waiter)
            || !streams.Contains(s))
        {
            if (descriptor >= 0)
            {
                if (tls && leg is not null)
                {
                    leg.Close();
                }
                else if (descriptor >= 0)
                {
                    if (closeDescriptor is not null)
                        closeDescriptor(descriptor);
                    else
                        LinuxEpollNative.Close(descriptor);
                }
            }

            originPool?.ReleaseLive(originKey);
            return;
        }

        s.OriginWaiter = null;
        if (descriptor < 0)
        {
            s.OriginLiveHeld = true;
            if (tls)
                StartTlsOriginDial(s);
            else
                StartPlainOriginDial(s);
            UpdateInterest();
            return;
        }

        s.OriginLiveHeld = true;
        if (tls)
        {
            s.Origin = leg!;
            s.OriginDescriptor = descriptor;
            s.FromPooledTls = true;
            s.PooledTlsPristine = true;
        }
        else
        {
            s.Origin = originLegFactory!(descriptor);
            s.OriginDescriptor = descriptor;
        }

        UpdateInterest();
    }

    private void CancelOriginWaiter(StreamState s)
    {
        if (s.OriginWaiter is null)
            return;

        originPool?.CancelWaiter(s.OriginWaiter);
        s.OriginWaiter = null;
    }

    private void ReleasePoolLive(StreamState s)
    {
        if (!s.OriginLiveHeld)
            return;

        s.OriginLiveHeld = false;
        originPool?.ReleaseLive(originKey);
    }

    /// <summary>
    ///     Attaches an off-shard origin-TLS handoff to the stream that requested it. A late completion (the stream or
    ///     loop is gone) releases the traffic keys and closes the descriptor here.
    /// </summary>
    internal void OnOriginTlsDialCompleted(int requestId, H2H1InlineOriginTlsDialResult result)
    {
        if (disposed)
        {
            result.DisposeLate(closeDescriptor);
            return;
        }

        StreamState? s = null;
        for (var i = 0; i < streams.Count; i++)
        {
            if (streams[i].PendingOriginTlsDial == requestId)
            {
                s = streams[i];
                break;
            }
        }

        if (s is null)
        {
            result.DisposeLate(closeDescriptor);
            return;
        }

        s.PendingOriginTlsDial = 0;
        if (result.Handoff is null || result.Descriptor < 0)
        {
            result.DisposeLate(closeDescriptor);
            ReleasePoolLive(s);
            FailStream(s, "HTTP/1 TLS origin dial failed.");
            return;
        }

        if (!H1InlineConnection.IsSupportedOriginTlsHandoff(result.Handoff, out _))
        {
            result.DisposeLate(closeDescriptor);
            ReleasePoolLive(s);
            FailStream(s, "HTTP/1 TLS origin handoff is not a TLS 1.3 AES-GCM session.");
            return;
        }

        if (originTlsLegFactory is null)
        {
            result.DisposeLate(closeDescriptor);
            ReleasePoolLive(s);
            FailStream(s, "No origin TLS leg factory is configured for this inline loop.");
            return;
        }

        IH2H1InlineOriginLeg leg;
        try
        {
            leg = originTlsLegFactory(result.Descriptor, result.Handoff);
        }
        catch (Exception)
        {
            result.DisposeLate(closeDescriptor);
            ReleasePoolLive(s);
            FailStream(s, "HTTP/1 TLS origin leg could not be created.");
            return;
        }

        s.Origin = leg;
        s.OriginDescriptor = result.Descriptor;
        s.FromPooledTls = false;
        s.PooledTlsPristine = false;
        Drive();
    }

    private bool TryRetryStalePooledTls(StreamState s)
    {
        if (!originTls || !s.FromPooledTls || !s.PooledTlsPristine || s.RetriedOriginTls)
            return false;

        var leg = s.Origin;
        s.Origin = null;
        s.OriginDescriptor = -1;
        s.FromPooledTls = false;
        s.PooledTlsPristine = false;
        s.RetriedOriginTls = true;
        leg?.Close();
        ReleasePoolLive(s);
        return EnsureTlsOriginReady(s);
    }

    private void AdoptConnectedOriginDial(StreamState s)
    {
        var current = s.Dial;
        if (current is null)
            return;

        var descriptor = current.TakeDescriptor();
        if (descriptor < 0)
        {
            s.Dial = null;
            current.Dispose();
            FailStream(s, "HTTP/1 origin dial completed without a descriptor.");
            return;
        }

        var leg = originLegFactory!(descriptor);
        s.Dial = null;
        current.Dispose();
        s.Origin = leg;
        s.OriginDescriptor = descriptor;
    }

    private void FailOriginDial(StreamState s)
    {
        var current = s.Dial;
        if (current is null)
            return;

        var failure = current.Failure;
        s.Dial = null;
        current.Dispose();
        ReleasePoolLive(s);
        FailStream(s, "HTTP/1 origin dial failed: " + failure + ".");
    }

    private void OnConnectionStreamTeardown(int streamId)
    {
        if (disposed)
            return;

        var s = FindStream(streamId);
        if (s is null)
            return;

        TeardownStream(s);
    }

    private void AppendOriginWrite(StreamState s, ReadOnlySpan<byte> data)
    {
        if (IsDead || data.IsEmpty)
            return;

        var buffer = s.OriginWrite;
        if (buffer is null)
            return;

        if (s.OriginWriteStart == s.OriginWriteEnd)
        {
            s.OriginWriteStart = 0;
            s.OriginWriteEnd = 0;
        }

        if (s.OriginWriteEnd + data.Length > buffer.Length)
        {
            var pending = s.OriginWriteEnd - s.OriginWriteStart;
            if (pending > 0)
                Buffer.BlockCopy(buffer, s.OriginWriteStart, buffer, 0, pending);
            s.OriginWriteStart = 0;
            s.OriginWriteEnd = pending;
        }

        if (s.OriginWriteEnd + data.Length > buffer.Length)
        {
            Fail("HTTP/1 origin request bytes exceed the 64 KiB inline write buffer.");
            return;
        }

        data.CopyTo(buffer.AsSpan(s.OriginWriteEnd));
        s.OriginWriteEnd += data.Length;
        FlushOriginWrite(s);
    }

    private void FlushAllOriginWrites()
    {
        var turns = streams.Count;
        for (var n = 0; n < turns && n < streams.Count; n++)
        {
            FlushOriginWrite(streams[n]);
            if (IsDead)
                return;
        }
    }

    private void FlushOriginWrite(StreamState s)
    {
        var leg = s.Origin;
        var buffer = s.OriginWrite;
        if (leg is null || buffer is null)
            return;

        while (s.OriginWriteStart < s.OriginWriteEnd)
        {
            var status = leg.Write(
                buffer.AsSpan(s.OriginWriteStart, s.OriginWriteEnd - s.OriginWriteStart),
                out var written);
            if (status == H2H1InlineIoStatus.Progress && written > 0)
            {
                s.OriginWriteStart += written;
                if (originTls)
                    s.PooledTlsPristine = false;
                continue;
            }

            if (status == H2H1InlineIoStatus.Closed)
            {
                if (TryRetryStalePooledTls(s))
                {
                    leg = s.Origin;
                    if (leg is null)
                        return;
                    continue;
                }

                Fail("HTTP/1 origin closed while the request was being written.");
                return;
            }

            return;
        }

        s.OriginWriteStart = 0;
        s.OriginWriteEnd = 0;
    }

    private void AppendDownstream(ReadOnlySpan<byte> data)
    {
        if (connectionFailed || data.IsEmpty)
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

    private bool TryPrepareDownstreamSpace(int needed, int limit)
    {
        if (needed > limit)
            return false;

        if (downstreamSendEnd - downstreamSendStart + needed <= limit)
            return true;

        FlushDownstream();
        if (connectionFailed)
            return false;

        return downstreamSendEnd - downstreamSendStart + needed <= limit;
    }

    private bool TryPrepareDataFrameSpace(int frameBytes) =>
        TryPrepareDownstreamSpace(frameBytes, MaxStagedDataBytes);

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
                downstreamWriteBlocked = false;
                Fail("Downstream descriptor closed while writing frames.");
                return;
            }

            downstreamWriteBlocked = true;
            return;
        }

        downstreamSendStart = 0;
        downstreamSendEnd = 0;
        downstreamWriteBlocked = false;
    }

    private void Drive()
    {
        if (connectionFailed)
        {
            UpdateInterest();
            return;
        }

        FlushDownstream();
        if (connectionFailed)
        {
            UpdateInterest();
            return;
        }

        FlushAllOriginWrites();
        if (connectionFailed)
        {
            UpdateInterest();
            return;
        }

        PumpAllStreams();
        UpdateInterest();
    }

    private void PumpAllStreams()
    {
        var turns = streams.Count;
        for (var n = 0; n < turns && streams.Count > 0; n++)
        {
            if (roundRobinCursor >= streams.Count)
                roundRobinCursor = 0;

            var s = streams[roundRobinCursor];
            PumpStream(s);
            if (connectionFailed)
                return;

            FlushDownstream();
            if (connectionFailed)
                return;

            var index = streams.IndexOf(s);
            if (index < 0)
            {
                if (roundRobinCursor >= streams.Count)
                    roundRobinCursor = 0;
            }
            else
            {
                roundRobinCursor = (index + 1) % streams.Count;
            }

            if (connectionFailed)
                return;
        }
    }

    private void PumpStream(StreamState s)
    {
        if (s.Dial is not null)
        {
            if (s.Dial.Status != H2H1InlineDialStatus.Connected)
                return;
            AdoptConnectedOriginDial(s);
            if (connectionFailed || FindStream(s.StreamId) is null)
                return;
        }

        var leg = s.Origin;
        if (leg is null)
            return;

        if (s.OriginWriteStart < s.OriginWriteEnd)
            return;

        if (!s.AwaitingResponse)
            return;

        if (s.State == H2H1InlineLoopState.Open)
            s.State = H2H1InlineLoopState.ResponseHead;

        switch (s.State)
        {
            case H2H1InlineLoopState.ResponseHead:
                PumpResponseHead(s, leg);
                break;
            case H2H1InlineLoopState.ResponseBody:
                PumpResponseBody(s, leg);
                break;
            case H2H1InlineLoopState.FlowBlocked:
                if (HasSendCredit(s.StreamId))
                {
                    s.State = H2H1InlineLoopState.ResponseBody;
                    PumpResponseBody(s, leg);
                }

                break;
        }
    }

    private void PumpResponseHead(StreamState s, IH2H1InlineOriginLeg leg)
    {
        var buffer = s.OriginRead;
        if (buffer is null)
            return;

        while (s.State == H2H1InlineLoopState.ResponseHead)
        {
            if (downstreamWriteBlocked)
                return;

            var head = H2H1HpackResponseReader.TryParseInline(
                buffer.AsSpan(0, s.OriginReadFilled),
                default,
                hpack,
                0,
                hpack.Length);
            if (head.Kind == H2H1HpackResponseReader.InlineKind.Ok)
            {
                if (head.IsInterim)
                {
                    if (!EmitInterimHead(s, head))
                        return;

                    if (downstreamWriteBlocked)
                        return;

                    continue;
                }

                HandleResponseHead(s, head);
                return;
            }

            if (head.Kind is H2H1HpackResponseReader.InlineKind.Error or H2H1HpackResponseReader.InlineKind.Overflow)
            {
                Fail(head.Kind == H2H1HpackResponseReader.InlineKind.Overflow
                    ? "HTTP/1 origin response header block exceeds the inline HPACK buffer."
                    : head.Error ?? "HTTP/1 origin response head was not usable.");
                return;
            }

            if (s.OriginReadFilled >= buffer.Length)
            {
                Fail("HTTP/1 origin response header block exceeds the 64 KiB inline buffer.");
                return;
            }

            var status = leg.Read(buffer.AsSpan(s.OriginReadFilled), out var read);
            if (status == H2H1InlineIoStatus.Closed)
            {
                Fail("HTTP/1 origin closed before the response header block ended.");
                return;
            }

            if (status == H2H1InlineIoStatus.WouldBlock || read <= 0)
                return;

            s.OriginReadFilled += read;
        }
    }

    private bool EmitInterimHead(StreamState s, H2H1HpackResponseReader.InlineHead head)
    {
        if (head.HpackLength + Http2WireBufferPool.FrameHeaderBytes > downstreamSend.Length)
        {
            Fail("HTTP/1 origin interim response header block exceeds the inline send buffer.");
            return false;
        }

        ConsumeOriginBytes(s, head.Consumed);
        AppendFrame(
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders,
            s.StreamId,
            hpack.AsSpan(0, head.HpackLength));
        FlushDownstream();
        return !connectionFailed;
    }

    private void HandleResponseHead(StreamState s, H2H1HpackResponseReader.InlineHead head)
    {
        if (head.IsInterim)
        {
            Fail("Interim HTTP/1 responses must be framed before the final response head.");
            return;
        }

        s.CloseOriginAfterResponse = head.ConnectionClose;
        var noBody = connectionState.IsHeadRequest(s.StreamId)
            || head.StatusCode == 204
            || head.StatusCode == 304;
        if (noBody)
        {
            if (head.HpackLength + Http2WireBufferPool.FrameHeaderBytes > downstreamSend.Length)
            {
                Fail("HTTP/1 origin response header block exceeds the inline send buffer.");
                return;
            }

            ConsumeOriginBytes(s, head.Consumed);
            AppendFrame(
                Http2FrameType.Headers,
                Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
                s.StreamId,
                hpack.AsSpan(0, head.HpackLength));
            FlushDownstream();
            if (!connectionFailed)
                CompleteStream(s);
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

        s.ResponseContentLength = head.IsChunked ? 0 : head.ContentLength;
        s.ResponseBodyEmitted = 0;
        s.ResponseChunked = head.IsChunked;
        s.ChunkPhase = H2H1InlineChunkPhase.SizeLine;
        s.ChunkRemaining = 0;
        ConsumeOriginBytes(s, head.Consumed);

        var endStream = !s.ResponseChunked && s.ResponseContentLength == 0;
        var flags = endStream
            ? Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream
            : Http2FrameFlag.EndHeaders;
        AppendFrame(Http2FrameType.Headers, flags, s.StreamId, hpack.AsSpan(0, head.HpackLength));
        FlushDownstream();
        if (connectionFailed)
            return;

        if (endStream)
        {
            CompleteStream(s);
            return;
        }

        s.State = H2H1InlineLoopState.ResponseBody;
        if (!downstreamWriteBlocked && s.Origin is not null)
            PumpResponseBody(s, s.Origin);
    }

    private void ConsumeOriginBytes(StreamState s, int count)
    {
        var buffer = s.OriginRead;
        if (count <= 0 || buffer is null)
            return;

        if (count > s.OriginReadFilled)
            count = s.OriginReadFilled;
        var remaining = s.OriginReadFilled - count;
        if (remaining > 0)
            Buffer.BlockCopy(buffer, count, buffer, 0, remaining);
        s.OriginReadFilled = remaining;
    }

    private void PumpResponseBody(StreamState s, IH2H1InlineOriginLeg leg)
    {
        if (s.ResponseChunked)
            PumpChunkedResponseBody(s, leg);
        else
            PumpContentLengthResponseBody(s, leg);
    }

    private void PumpContentLengthResponseBody(StreamState s, IH2H1InlineOriginLeg leg)
    {
        var buffer = s.OriginRead;
        if (buffer is null)
            return;

        while (s.State == H2H1InlineLoopState.ResponseBody)
        {
            if (downstreamWriteBlocked)
                return;

            var remainingBody = s.ResponseContentLength - s.ResponseBodyEmitted;
            if (remainingBody <= 0)
            {
                CompleteStream(s);
                return;
            }

            if (s.OriginReadFilled == 0)
            {
                if (!HasSendCredit(s.StreamId))
                {
                    s.State = H2H1InlineLoopState.FlowBlocked;
                    return;
                }

                var status = leg.Read(buffer, out var read);
                if (status == H2H1InlineIoStatus.Closed)
                {
                    Fail("HTTP/1 origin closed before the response body completed.");
                    return;
                }

                if (status == H2H1InlineIoStatus.WouldBlock || read <= 0)
                    return;

                s.OriginReadFilled = read;
            }

            var want = (int)Math.Min(
                Math.Min(s.OriginReadFilled, remainingBody),
                Http2WireBufferPool.MaxRecordAlignedDataPayloadBytes);
            if (!TryPrepareDataFrameSpace(Http2WireBufferPool.FrameHeaderBytes + want))
                return;

            var reserved = connectionState.Flow.TryReservePartial(s.StreamId, want);
            if (reserved <= 0)
            {
                s.State = H2H1InlineLoopState.FlowBlocked;
                return;
            }

            var endStream = reserved == remainingBody;
            var flags = endStream ? Http2FrameFlag.EndStream : (Http2FrameFlag)0;
            AppendFrame(Http2FrameType.Data, flags, s.StreamId, buffer.AsSpan(0, reserved));
            if (connectionFailed)
                return;

            ConsumeOriginBytes(s, reserved);
            s.ResponseBodyEmitted += reserved;
            if (endStream)
            {
                CompleteStream(s);
                return;
            }
        }
    }

    private void PumpChunkedResponseBody(StreamState s, IH2H1InlineOriginLeg leg)
    {
        var buffer = s.OriginRead;
        if (buffer is null)
            return;

        while (s.State == H2H1InlineLoopState.ResponseBody)
        {
            if (downstreamWriteBlocked)
                return;

            switch (s.ChunkPhase)
            {
                case H2H1InlineChunkPhase.SizeLine:
                {
                    var window = buffer.AsSpan(0, s.OriginReadFilled);
                    var lineEnd = window.IndexOf((byte)'\n');
                    if (lineEnd < 0)
                    {
                        if (!EnsureChunkedRead(s, leg))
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

                    ConsumeOriginBytes(s, lineEnd + 1);
                    if (size == 0)
                    {
                        s.ChunkPhase = H2H1InlineChunkPhase.Trailers;
                        continue;
                    }

                    s.ChunkRemaining = size;
                    s.ChunkPhase = H2H1InlineChunkPhase.Data;
                    continue;
                }

                case H2H1InlineChunkPhase.Data:
                {
                    if (s.ChunkRemaining <= 0)
                    {
                        s.ChunkPhase = H2H1InlineChunkPhase.DataCrlf;
                        continue;
                    }

                    if (s.OriginReadFilled == 0)
                    {
                        if (!EnsureChunkedRead(s, leg))
                            return;

                        continue;
                    }

                    var want = (int)Math.Min(
                        Math.Min(s.OriginReadFilled, s.ChunkRemaining),
                        Http2WireBufferPool.MaxRecordAlignedDataPayloadBytes);
                    if (!TryPrepareDataFrameSpace(Http2WireBufferPool.FrameHeaderBytes + want))
                        return;

                    var reserved = connectionState.Flow.TryReservePartial(s.StreamId, want);
                    if (reserved <= 0)
                    {
                        s.State = H2H1InlineLoopState.FlowBlocked;
                        return;
                    }

                    AppendFrame(Http2FrameType.Data, (Http2FrameFlag)0, s.StreamId, buffer.AsSpan(0, reserved));
                    if (connectionFailed)
                        return;

                    ConsumeOriginBytes(s, reserved);
                    s.ChunkRemaining -= reserved;
                    s.ResponseBodyEmitted += reserved;
                    continue;
                }

                case H2H1InlineChunkPhase.DataCrlf:
                {
                    if (s.OriginReadFilled < 2)
                    {
                        if (!EnsureChunkedRead(s, leg))
                            return;

                        continue;
                    }

                    if (buffer[0] != (byte)'\r' || buffer[1] != (byte)'\n')
                    {
                        Fail("HTTP/1 origin chunk data was not CRLF terminated.");
                        return;
                    }

                    ConsumeOriginBytes(s, 2);
                    s.ChunkPhase = H2H1InlineChunkPhase.SizeLine;
                    continue;
                }

                case H2H1InlineChunkPhase.Trailers:
                {
                    var trailerLength = FindTrailerTerminator(buffer.AsSpan(0, s.OriginReadFilled));
                    if (trailerLength < 0)
                    {
                        if (!EnsureChunkedRead(s, leg))
                            return;

                        continue;
                    }

                    if (!EmitResponseTrailers(s, buffer.AsSpan(0, trailerLength)))
                        return;

                    ConsumeOriginBytes(s, trailerLength);
                    CompleteStream(s);
                    return;
                }
            }
        }
    }

    private bool EnsureChunkedRead(StreamState s, IH2H1InlineOriginLeg leg)
    {
        var buffer = s.OriginRead;
        if (buffer is null)
            return false;

        if (!HasSendCredit(s.StreamId))
        {
            s.State = H2H1InlineLoopState.FlowBlocked;
            return false;
        }

        if (s.OriginReadFilled >= buffer.Length)
        {
            Fail("HTTP/1 origin chunked response framing exceeds the 64 KiB inline buffer.");
            return false;
        }

        var status = leg.Read(
            buffer.AsSpan(s.OriginReadFilled, buffer.Length - s.OriginReadFilled),
            out var read);
        if (status == H2H1InlineIoStatus.Closed)
        {
            Fail("HTTP/1 origin closed before the chunked response completed.");
            return false;
        }

        if (status == H2H1InlineIoStatus.WouldBlock || read <= 0)
            return false;

        s.OriginReadFilled += read;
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

    private bool EmitResponseTrailers(StreamState s, ReadOnlySpan<byte> trailerBlock)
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
            AppendFrame(Http2FrameType.Data, Http2FrameFlag.EndStream, s.StreamId, ReadOnlySpan<byte>.Empty);
            if (connectionFailed)
                return false;

            FlushDownstream();
            return !connectionFailed;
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
            s.StreamId);
        AppendDownstream(header);
        AppendDownstream(hpack.AsSpan(0, hpackLength));
        if (connectionFailed)
            return false;

        FlushDownstream();
        return !connectionFailed;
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

    private StreamState? FindStream(int streamId)
    {
        for (var i = 0; i < streams.Count; i++)
        {
            if (streams[i].StreamId == streamId)
                return streams[i];
        }

        return null;
    }

    private void CompleteStream(StreamState s)
    {
        s.State = H2H1InlineLoopState.Completed;
        ReleaseOrigin(s, closeAlways: false);
        if (s.Dial is not null)
        {
            s.Dial.Dispose();
            s.Dial = null;
        }

        connectionState.ReleaseStream(s.StreamId);
        RemoveStream(s, H2H1InlineLoopState.Completed);
    }

    private void TeardownStream(StreamState s)
    {
        s.State = H2H1InlineLoopState.Completed;
        if (s.Dial is not null)
        {
            s.Dial.Dispose();
            s.Dial = null;
        }

        ReleaseOrigin(s, closeAlways: true);
        RemoveStream(s, H2H1InlineLoopState.Completed);
    }

    private void ReleaseOrigin(StreamState s, bool closeAlways)
    {
        if (s.OriginReleased)
            return;

        s.OriginReleased = true;
        CancelOriginWaiter(s);
        var leg = s.Origin;
        s.Origin = null;
        var descriptor = s.OriginDescriptor;
        s.OriginDescriptor = -1;
        if (leg is null)
        {
            s.PendingOriginTlsDial = 0;
            ReleasePoolLive(s);
            return;
        }

        if (s.FromPinnedOrigin)
        {
            if (s.CloseOriginAfterResponse || closeAlways)
                leg.Close();
            else
                pinnedOrigin = leg;
            return;
        }

        if (!closeAlways
            && !s.CloseOriginAfterResponse
            && !connectionFailed
            && !connectionState.IsDraining
            && originPool is not null
            && descriptor >= 0)
        {
            var returned = originTls
                ? originPool.Return(originKey, descriptor, leg, tls: true)
                : originPool.Return(originKey, descriptor, null, tls: false);
            s.OriginLiveHeld = false;
            if (returned)
                return;

            leg.Close();
            return;
        }

        leg.Close();
        ReleasePoolLive(s);
    }

    private void RemoveStream(StreamState s, H2H1InlineLoopState terminalState)
    {
        streams.Remove(s);
        s.ReleaseBuffers();
        lastTerminalState = terminalState;
        if (streams.Count == 0 && roundRobinCursor >= 0)
            roundRobinCursor = 0;
    }

    private void FailStream(StreamState s, string reason)
    {
        s.State = H2H1InlineLoopState.Failed;
        lastStreamFailureReason = reason;
        if (s.Dial is not null)
        {
            s.Dial.Dispose();
            s.Dial = null;
        }

        ReleaseOrigin(s, closeAlways: true);
        connectionState.ReleaseStream(s.StreamId);
        RemoveStream(s, H2H1InlineLoopState.Failed);
        UpdateInterest();
    }

    private void Fail(string reason)
    {
        if (connectionFailed)
            return;

        connectionFailed = true;
        connectionFailureReason = reason;
        UpdateInterest();
    }

    private void UpdateInterest()
    {
        if (disposed || connectionFailed
            || (streams.Count == 0 && sawStream && lastTerminalState == H2H1InlineLoopState.Failed))
        {
            Interest = H2H1InlineInterest.None;
            return;
        }

        var bits = H2H1InlineInterest.DownstreamRead;
        if (DownstreamSendPending)
            bits |= H2H1InlineInterest.DownstreamWrite;

        var originWrite = false;
        var originRead = false;
        for (var i = 0; i < streams.Count; i++)
        {
            var s = streams[i];
            if (s.Dial is not null && s.Dial.Status == H2H1InlineDialStatus.Dialing)
                originWrite = true;
            if (s.OriginWriteStart < s.OriginWriteEnd)
                originWrite = true;

            if (DownstreamSendPending || s.Origin is null || s.Dial is not null)
                continue;

            if (s.OriginWriteStart < s.OriginWriteEnd || !s.AwaitingResponse)
                continue;

            var read = s.OriginRead;
            if (read is null)
                continue;

            if (s.State == H2H1InlineLoopState.ResponseHead)
                originRead = true;
            else if (s.State == H2H1InlineLoopState.ResponseBody
                && (s.OriginReadFilled == 0 || s.ResponseChunked)
                && s.OriginReadFilled < read.Length)
                originRead = true;
        }

        if (originWrite)
            bits |= H2H1InlineInterest.OriginWrite;
        if (originRead)
            bits |= H2H1InlineInterest.OriginRead;

        Interest = bits;
    }

    private bool DownstreamSendPending => downstreamSendStart < downstreamSendEnd;

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        Interest = H2H1InlineInterest.None;
        for (var i = 0; i < streams.Count; i++)
            CancelOriginWaiter(streams[i]);
        for (var i = 0; i < streams.Count; i++)
        {
            var s = streams[i];
            s.PendingOriginTlsDial = 0;
            var dial = s.Dial;
            s.Dial = null;
            dial?.Dispose();
            var leg = s.Origin;
            s.Origin = null;
            leg?.Close();
            ReleasePoolLive(s);
            s.ReleaseBuffers();
        }

        streams.Clear();
        var pin = pinnedOrigin;
        pinnedOrigin = null;
        pin?.Close();
        downstream.Close();
        connectionState.Dispose();
        Http2WireBufferPool.Shared.Return(downstreamPlaintext);
        Http2WireBufferPool.Shared.Return(downstreamSend);
        Http2WireBufferPool.Shared.Return(hpack);
    }
}
