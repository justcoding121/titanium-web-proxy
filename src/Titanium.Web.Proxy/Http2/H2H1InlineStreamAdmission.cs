using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Http2;

/// <summary>Outcome of admitting a new client HEADERS stream on an inline H2→H1c connection.</summary>
internal enum H2H1InlineAdmissionDecision
{
    /// <summary>The stream is admitted and accounted against the concurrent-stream budget.</summary>
    Admitted = 0,

    /// <summary>Refuse the stream with RST_STREAM(REFUSED_STREAM); the connection and other streams stay intact.</summary>
    RefusedStream = 1
}

/// <summary>
///     Stream-admission gate for one admitted H2→H1c inline connection. It enforces the proxy's
///     SETTINGS_MAX_CONCURRENT_STREAMS budget (RFC 9113 §5.1.2) and refuses <c>:method=CONNECT</c> per
///     stream with REFUSED_STREAM so a refused stream never affects the connection or a sibling stream.
///     The owning <c>H1InlineReactor.Shard</c> thread is the only thread that calls it: no locks, no waiters
///     and no allocations on the admission decision path beyond set growth.
/// </summary>
internal sealed class H2H1InlineStreamAdmission
{
    private readonly HashSet<int> activeStreams = new();
    private int maxConcurrentStreams;

    internal H2H1InlineStreamAdmission(int maxConcurrentStreams)
    {
        this.maxConcurrentStreams = Math.Max(0, maxConcurrentStreams);
    }

    /// <summary>Effective concurrent-stream cap advertised to and enforced toward the client.</summary>
    internal int MaxConcurrentStreams => maxConcurrentStreams;

    /// <summary>Number of streams currently admitted and not yet released.</summary>
    internal int ActiveStreams => activeStreams.Count;

    /// <summary>Applies a new advertised/acknowledged SETTINGS_MAX_CONCURRENT_STREAMS value.</summary>
    internal void UpdateMaxConcurrentStreams(int value)
    {
        maxConcurrentStreams = Math.Max(0, value);
    }

    /// <summary>
    ///     Decides a new client-initiated HEADERS stream from the decoded <c>:method</c> pseudo-header.
    ///     <c>CONNECT</c> is refused before the budget is touched, so a refused CONNECT never consumes a
    ///     concurrent-stream slot. A stream beyond <see cref="MaxConcurrentStreams" /> or a duplicate active
    ///     stream id is refused with <see cref="H2H1InlineAdmissionDecision.RefusedStream" />.
    /// </summary>
    internal H2H1InlineAdmissionDecision TryAdmit(int streamId, ReadOnlySpan<char> method)
    {
        if (method.Equals("CONNECT", StringComparison.Ordinal))
            return H2H1InlineAdmissionDecision.RefusedStream;

        if (activeStreams.Count >= maxConcurrentStreams)
            return H2H1InlineAdmissionDecision.RefusedStream;

        if (!activeStreams.Add(streamId))
            return H2H1InlineAdmissionDecision.RefusedStream;

        return H2H1InlineAdmissionDecision.Admitted;
    }

    /// <summary>Releases a stream's concurrent-stream slot once it completes or is reset.</summary>
    internal void Release(int streamId)
    {
        activeStreams.Remove(streamId);
    }
}

/// <summary>
///     Writes the RST_STREAM(REFUSED_STREAM) frame produced by a stream admission refusal into a caller-owned
///     small-object-heap buffer. The frame is exactly 13 bytes (9-byte header plus the 4-byte error code).
/// </summary>
internal static class H2H1InlineResetFrame
{
    /// <summary>Wire size of a RST_STREAM frame carrying only its 4-byte error code.</summary>
    internal const int RefusedStreamBytes = 13;

    internal static void WriteRefusedStream(Span<byte> destination, int streamId)
    {
        Http2FrameHeader.Write(destination, 4, Http2FrameType.RstStream, (Http2FrameFlag)0, streamId);
        BinaryPrimitives.WriteUInt32BigEndian(
            destination.Slice(Http2WireBufferPool.FrameHeaderBytes, 4),
            (uint)Http2ErrorCode.RefusedStream);
    }
}
