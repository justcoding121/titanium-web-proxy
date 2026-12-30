using System;
using System.Buffers;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Per-stream state tracked for the lifetime of one HTTP/2 stream (a single request/response pair
///     multiplexed on the connection), keyed by stream id in <see cref="Http2ConnectionState.Streams" />.
///     A stream is only removed from that registry - and only then may its id be reused by neither side,
///     per RFC 7540, though this proxy does not police reuse itself - once both halves are closed or it is
///     reset (RST_STREAM) or the connection goes away, not merely on the first END_STREAM seen (request and
///     response close independently).
/// </summary>
internal sealed class Http2StreamState
{
    public Http2StreamState(int streamId)
    {
        StreamId = streamId;
        SessionArgs = null;
        IsCompressedRelay = true;
        Cancellation = new CancellationTokenSource();
    }

    public Http2StreamState(int streamId, SessionEventArgs sessionArgs)
    {
        StreamId = streamId;
        SessionArgs = sessionArgs;
        IsCompressedRelay = false;
        Cancellation = new CancellationTokenSource();
    }

    public int StreamId { get; private set; }

    public SessionEventArgs? SessionArgs { get; private set; }

    public bool IsCompressedRelay { get; private set; }

    /// <summary>
    ///     Original compressed HEADERS block captured during decode when interception is on but the
    ///     topology could use compressed-relay. After noop-safe BeforeRequest/BeforeResponse the block
    ///     is forwarded verbatim instead of HPACK re-encode.
    /// </summary>
    internal byte[]? CapturedCompressedHeaders { get; set; }

    /// <summary>Unique-header snapshot after wire decode / seed for append-only relay diff.</summary>
    internal MitmCompressedRelayHelper.HeaderRelayBaseline HeadersRelayBaseline { get; set; }

    /// <summary>Request <c>:method</c> snapshot for intercept unchanged check (request leg only).</summary>
    internal string? CapturedMethod { get; set; }

    /// <summary>Request <c>:path</c> snapshot.</summary>
    internal ByteString CapturedPath { get; set; }

    /// <summary>Request <c>:authority</c> snapshot.</summary>
    internal ByteString CapturedAuthority { get; set; }

    /// <summary>Response <c>:status</c> snapshot for intercept unchanged check.</summary>
    internal int CapturedStatusCode { get; set; }

    /// <summary>
    ///     After intercept handlers leave request headers unchanged: client→origin DATA uses the
    ///     compressed-relay wire path. Response DATA stays on the session path until response HEADERS
    ///     are similarly committed (avoids DATA overtaking response HEADERS).
    /// </summary>
    internal bool RequestDataCompressedRelay { get; set; }

    /// <summary>
    ///     After intercept handlers leave response headers unchanged: origin→client DATA uses compressed relay.
    /// </summary>
    internal bool ResponseDataCompressedRelay { get; set; }

    /// <summary>Response headers or response DATA have been forwarded on a compressed relay.</summary>
    internal bool ResponseHeadersForwarded { get; set; }

    /// <summary>Mark request-side DATA for compressed relay after unchanged BeforeRequest.</summary>
    internal void EnableRequestDataCompressedRelay()
    {
        RequestDataCompressedRelay = true;
        CapturedCompressedHeaders = null;
    }

    /// <summary>Mark response-side DATA for compressed relay after unchanged BeforeResponse.</summary>
    internal void EnableResponseDataCompressedRelay()
    {
        ResponseDataCompressedRelay = true;
        IsCompressedRelay = true;
        CapturedCompressedHeaders = null;
        // Compressed HEADERS bypass QueueSendHeader, which is the only other writer of this flag.
        // Trailer re-encode after a handler edit must still be admitted onto the writer FIFO.
        // ResponseHeadersForwarded stays false until the HEADERS frame is actually queued.
        if (SessionArgs?.HttpClient.Response is { } response)
            response.Http2HeadersQueued = true;
    }

    /// <summary>The response HEADERS frame is on the client writer.</summary>
    internal void NoteResponseHeadersQueued() => ResponseHeadersForwarded = true;

    /// <summary>
    ///     Cancelled when this stream is individually reset (RST_STREAM) or the peer GOAWAYs past it, so a
    ///     body/before-handler waiter or synthetic-response task blocked only on this stream can unblock
    ///     without tearing down every other multiplexed stream on the connection.
    /// </summary>
    public CancellationTokenSource Cancellation { get; private set; }

    private volatile bool requestClosed;

    private volatile bool responseClosed;

    private volatile bool uploadAbandoned;

    /// <summary>True once the request side (client -> proxy -> server) has seen END_STREAM or been reset.</summary>
    public bool RequestClosed { get => requestClosed; set => requestClosed = value; }

    /// <summary>True once the response side (server -> proxy -> client) has seen END_STREAM or been reset.</summary>
    public bool ResponseClosed { get => responseClosed; set => responseClosed = value; }

    /// <summary>
    ///     True once the origin reset this stream after it had already answered, while the client was still
    ///     uploading. The request half is dead toward the origin, so no further request bytes may be
    ///     forwarded, but the client→proxy half is still open: the trailing DATA must be consumed for
    ///     flow-control hygiene and the shell must stay registered until the client's own END_STREAM.
    ///     <para>
    ///         Distinct from <see cref="RequestClosed"/> on purpose. Setting that flag here would make
    ///         <see cref="IsClosed"/> true immediately (the response half is already closed), which
    ///         removed the shell mid-upload and answered the client's remaining DATA with
    ///         <c>RST_STREAM(STREAM_CLOSED)</c> — the exact failure an early-response origin (origin
    ///         answers after 8 KiB of a 64 KiB upload) produces.
    ///     </para>
    /// </summary>
    public bool UploadAbandoned { get => uploadAbandoned; set => uploadAbandoned = value; }

    /// <summary>
    ///     Set once a synthetic (proxy-generated) response has been dispatched for this stream so its
    ///     background task (tracked in <see cref="Http2ConnectionState.PendingSynthetics" />) can be found
    ///     and observed/cancelled on RST_STREAM/GOAWAY without scanning the whole bag.
    /// </summary>
    public Task? SyntheticTask { get; set; }

    public bool IsClosed => RequestClosed && ResponseClosed;

    /// <summary>
    ///     Guards <c>AfterResponse</c> + <c>Dispose</c> so they run exactly once for this stream's
    ///     <see cref="SessionArgs" /> regardless of which of the three possible termination paths
    ///     (normal end-stream on both directions, RST_STREAM, or connection teardown with the stream still
    ///     open) observes completion first. 0 = not yet finalized, 1 = finalized. Mutated only via
    ///     <see cref="System.Threading.Interlocked.CompareExchange(ref int, int, int)" />.
    /// </summary>
    public int FinalizedFlag;

    /// <summary>
    ///     RFC 8441: set to <see langword="true"/> when this stream was opened as an extended CONNECT
    ///     request (i.e. <c>:method = CONNECT</c> with a <c>:protocol</c> pseudo-header). The relay
    ///     uses this flag to switch DATA frame handling to the appropriate WebSocket-tunnel path.
    /// </summary>
    public bool IsExtendedConnect { get; set; }

    /// <summary>
    ///     RFC 8441: the value of the <c>:protocol</c> pseudo-header for this extended CONNECT stream
    ///     (e.g. <c>"websocket"</c>). Only meaningful when <see cref="IsExtendedConnect"/> is true.
    /// </summary>
    public string? ExtendedConnectProtocol { get; set; }

    /// <summary>
    ///     RFC 8441: set to <see langword="true"/> once a final 2xx response to this extended CONNECT
    ///     request has been forwarded to the client, establishing the native h2↔h2 tunnel.  DATA frames on
    ///     this stream bypass the HTTP body API once this flag is set; any subsequent HEADERS/CONTINUATION
    ///     frame is a stream-level PROTOCOL_ERROR (RFC 9113 §8.5).
    /// </summary>
    public bool ExtendedConnectEstablished { get; set; }

    /// <summary>
    ///     RFC 8441: channel through which DATA-frame payloads arrive for this extended CONNECT tunnel
    ///     stream. Set by <see cref="ProxyServer.BridgeOnBeforeRequest"/> before the tunnel task starts,
    ///     so that DATA frames arriving immediately after the HEADERS frame are always routed correctly.
    ///     <see cref="Http2Helper"/> writes payloads here when <see cref="IsExtendedConnect"/> is true
    ///     and this channel is non-null, instead of following the normal body-buffering path.
    /// </summary>
    internal Channel<ReadOnlyMemory<byte>>? InboundTunnelChannel { get; set; }

    /// <summary>
    ///     Direct origin writer for an h2→h1 WebSocket tunnel. Takes the place of <see cref="InboundTunnelChannel"/>
    ///     so each DATA payload is not handed across a bounded channel.
    /// </summary>
    internal ExtendedConnectOriginSink? OriginSink { get; set; }

    /// <summary>
    ///     Bounded channel of inbound request DATA payloads for <see cref="IsExternalBridge"/> streams
    ///     when the body was not buffered via <c>GetRequestBody</c>. Each item is an ArrayPool-rented
    ///     buffer; the bridge reader must <c>ArrayPool&lt;byte&gt;.Return</c> after writing to the origin.
    /// </summary>
    internal Channel<(byte[] Buffer, int Length)>? InboundRequestBodyChannel { get; set; }

    /// <summary>Session-less H2→H1 reverse stream. No <see cref="SessionEventArgs"/> is attached.</summary>
    internal bool IsSessionlessH2H1 { get; set; }

    /// <summary>Bodiless H2→H1 stream kept off <see cref="Http2ConnectionState.Streams"/> and both flow maps.</summary>
    internal bool SessionlessUntracked { get; set; }

    /// <summary>Client send-flow was registered later because the response did not fit the initial window.</summary>
    internal bool SessionlessFlowRegistered { get; set; }

    /// <summary>Set synchronously when RST_STREAM wins the stream, before the token is cancelled.</summary>
    internal bool IsReset;

    /// <summary>Pooled inbound body for a small POST/PUT on the session-less path. The round trip returns it.</summary>
    internal H2H1InboundBody? SessionlessBody { get; set; }

    /// <summary>
    ///     1 once a single reader owns <see cref="InboundRequestBodyChannel"/>. The body pump and
    ///     reset/teardown drain both claim it; the loser must not <c>TryRead</c>.
    /// </summary>
    internal int RequestBodyReaderClaimed;

    /// <summary>Claims the single reader. False when reset/teardown or the pump already owns it.</summary>
    internal bool TryClaimRequestBodyReader() =>
        Interlocked.CompareExchange(ref RequestBodyReaderClaimed, 1, 0) == 0;

    /// <summary>
    ///     Completes the request-body writer. Drains and returns rented buffers only when this call
    ///     wins the single-reader claim. A pump that already owns the channel drains in its finally.
    /// </summary>
    internal void CompleteAndDrainRequestBodyChannel()
    {
        SessionlessBody?.Cancel();
        var channel = InboundRequestBodyChannel;
        if (channel == null)
            return;

        channel.Writer.TryComplete();
        if (!TryClaimRequestBodyReader())
            return;

        while (channel.Reader.TryRead(out var item))
        {
            if (item.Buffer != null)
                Http2WireBufferPool.Shared.Return(item.Buffer);
        }
    }

    /// <summary>
    ///     Completes when the queued origin HEADERS write for this stream has finished (or failed).
    ///     Client→origin DATA must await this so frames never overtake HEADERS on the wire.
    /// </summary>
    internal TaskCompletionSource? OriginHeadersFlushed { get; set; }

    /// <summary>
    ///     Set by an external bridge handler (e.g. the H2→H3 bridge) before returning from
    ///     <c>onBeforeRequest</c> to signal that it owns this stream's origin round trip and
    ///     response emission entirely.
    /// </summary>
    internal bool IsExternalBridge { get; set; }

    internal void ResetForCompressedRelay(int streamId)
    {
        StreamId = streamId;
        SessionArgs = null;
        IsCompressedRelay = true;
        ResetMutableFields();
    }

    internal void ResetForSessionless(int streamId)
    {
        StreamId = streamId;
        SessionArgs = null;
        IsCompressedRelay = false;
        ResetMutableFields();
        IsSessionlessH2H1 = true;
    }

    internal void ResetForSession(int streamId, SessionEventArgs sessionArgs)
    {
        StreamId = streamId;
        SessionArgs = sessionArgs;
        IsCompressedRelay = false;
        ResetMutableFields();
    }

    internal void PrepareForPool()
    {
        SessionArgs = null;
        // Prefer TryReset over dispose+new: compressed-relay streams churn one CTS per request
        // otherwise (Cancel on finalize path, then Return).
        ReplaceCancellationIfNotResettable();

        ResetMutableFields(preserveCancellation: true);
    }

    /// <summary>
    ///     RST / protocol-error teardown disposes the non-relay CTS before finalize returns the state to
    ///     the pool; <see cref="CancellationTokenSource.TryReset"/> throws on a disposed instance.
    /// </summary>
    private void ReplaceCancellationIfNotResettable()
    {
        bool reset;
        try
        {
            reset = Cancellation.TryReset();
        }
        catch (ObjectDisposedException)
        {
            reset = false;
        }

        if (reset)
            return;

        // A cancelled source may still be inside CancelAsync. Abandon it; disposing here races that call.
        Cancellation = new CancellationTokenSource();
    }

    private void ResetMutableFields(bool preserveCancellation = false)
    {
        if (!preserveCancellation)
            ReplaceCancellationIfNotResettable();

        RequestClosed = false;
        ResponseClosed = false;
        UploadAbandoned = false;
        SyntheticTask = null;
        FinalizedFlag = 0;
        IsExtendedConnect = false;
        ExtendedConnectProtocol = null;
        ExtendedConnectEstablished = false;
        InboundTunnelChannel = null;
        OriginSink = null;
        InboundRequestBodyChannel = null;
        RequestBodyReaderClaimed = 0;
        OriginHeadersFlushed = null;
        IsExternalBridge = false;
        CapturedCompressedHeaders = null;
        HeadersRelayBaseline = default;
        CapturedMethod = null;
        CapturedPath = default;
        CapturedAuthority = default;
        CapturedStatusCode = 0;
        RequestDataCompressedRelay = false;
        ResponseDataCompressedRelay = false;
        ResponseHeadersForwarded = false;
        IsSessionlessH2H1 = false;
        IsReset = false;
        SessionlessBody = null;
        SessionlessUntracked = false;
        SessionlessFlowRegistered = false;
    }
}
