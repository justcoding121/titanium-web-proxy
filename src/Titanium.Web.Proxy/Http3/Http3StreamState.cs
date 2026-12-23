using System.Threading;
using Titanium.Web.Proxy.EventArguments;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Per-stream state tracked for the lifetime of one HTTP/3 bidirectional request/response stream.
///     HTTP/3 streams are identified by QUIC stream IDs (64-bit integers; client-initiated bidirectional
///     streams use even stream IDs 0, 4, 8, … per QUIC draft RFC 9000 §2.1).
/// </summary>
internal sealed class Http3StreamState
{
    /// <param name="streamId">QUIC stream ID for this HTTP/3 request/response stream.</param>
    /// <param name="sessionArgs">
    ///     Per-request event arguments, or <see langword="null" /> on the H3→H2 request-only fast path
    ///     that never constructs <see cref="SessionEventArgs" />.
    /// </param>
    /// <param name="cancellation">
    ///     The <em>same</em> <see cref="CancellationTokenSource" /> <see cref="Http3RequestStream.HandleAsync" />
    ///     created for this stream — not a separate, unlinked instance. Passing a distinct CTS here would
    ///     make <see cref="Cancellation" /> purely decorative: cancelling it would not actually unblock
    ///     awaits inside the stream handler.
    /// </param>
    public Http3StreamState(long streamId, SessionEventArgs? sessionArgs, CancellationTokenSource cancellation)
    {
        StreamId = streamId;
        SessionArgs = sessionArgs;
        Cancellation = cancellation;
    }

    /// <summary>QUIC stream ID for this HTTP/3 request/response stream.</summary>
    public long StreamId { get; private set; }

    /// <summary>
    ///     Per-request event arguments, or <see langword="null" /> on the session-less H3→H2 fast path.
    /// </summary>
    public SessionEventArgs? SessionArgs { get; private set; }

    /// <summary>
    ///     Cancelled when this stream is individually reset (QUIC STOP_SENDING / RESET_STREAM) or when
    ///     the owning connection tears down while this stream is still open, so a body waiter or
    ///     before-handler task blocked only on this stream can unblock without waiting for every other
    ///     concurrent stream on the QUIC connection.
    /// </summary>
    public CancellationTokenSource Cancellation { get; private set; }

    /// <summary><see langword="true" /> once the request half-stream (client → proxy) has been fully read (END_STREAM).</summary>
    public bool RequestClosed { get; set; }

    /// <summary><see langword="true" /> once the response half-stream (proxy → client) has been fully sent.</summary>
    public bool ResponseClosed { get; set; }

    /// <summary><see langword="true" /> when both halves have closed.</summary>
    public bool IsClosed => RequestClosed && ResponseClosed;

    /// <summary>
    ///     Guards <c>AfterResponse</c> + <c>Dispose</c> so they execute exactly once for this stream's
    ///     <see cref="SessionArgs" /> regardless of which of the three possible termination paths (normal
    ///     end-stream on both directions, stream reset, or connection-level GOAWAY/teardown while the stream
    ///     is still open) observes completion first. 0 = not yet finalized, 1 = finalized. Mutated only via
    ///     <see cref="System.Threading.Interlocked.CompareExchange(ref int, int, int)" />.
    /// </summary>
    public int FinalizedFlag;

    public void Reset(long streamId, CancellationTokenSource cancellation)
    {
        StreamId = streamId;
        SessionArgs = null;
        Cancellation = cancellation;
        RequestClosed = false;
        ResponseClosed = false;
        FinalizedFlag = 0;
    }
}
