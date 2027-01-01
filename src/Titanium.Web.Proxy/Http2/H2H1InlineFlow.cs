using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Loop-affine downstream send-credit ledger for one admitted H2→H1c inline connection (RFC 9113 §6.9).
///     It tracks the connection window and one window per open stream and reserves credit without ever
///     waiting: there are no locks, no waiters, no timers, no <see cref="System.Threading.Tasks.Task" />s and
///     no async state machines. The owning <c>H1InlineReactor.Shard</c> thread is the only thread that calls
///     it, so every method is safe only when called from that shard thread; a short window parks the stream
///     with <see cref="FlowBlocked" /> and the loop resumes it inline after a later <see cref="Grant" />.
///     <para>
///         The ledger owns no buffers. Any buffer a caller rents for an inline frame is a small-object-heap
///         allocation no larger than 65,536 bytes; it never uses <c>System.IO.Pipelines</c> and never
///         allocates on the large-object heap.
///     </para>
/// </summary>
internal sealed class H2H1InlineFlow
{
    /// <summary>RFC 9113 §6.9.2 default initial flow-control window for the connection and every stream.</summary>
    internal const int InitialWindowSize = 65535;

    /// <summary>RFC 9113 §6.9.1: a flow-control window must never exceed 2^31-1.</summary>
    internal const long MaxWindow = int.MaxValue;

    private sealed class StreamCredit
    {
        internal long Window;
        internal bool Blocked;
    }

    private readonly Dictionary<int, StreamCredit> streams = new();
    private long connectionWindow = InitialWindowSize;
    private int initialStreamWindow = InitialWindowSize;

    /// <summary>Current connection-level send window.</summary>
    internal long ConnectionWindow => connectionWindow;

    /// <summary>Current initial window applied to newly registered streams.</summary>
    internal int InitialStreamWindow => initialStreamWindow;

    /// <summary>Number of streams whose send window is tracked.</summary>
    internal int TrackedStreamCount => streams.Count;

    /// <summary>Current send window for <paramref name="streamId" />, or 0 for an untracked stream.</summary>
    internal long StreamWindow(int streamId) =>
        streams.TryGetValue(streamId, out var stream) ? stream.Window : 0;

    /// <summary>
    ///     Begins tracking a new stream's send window, initialized to the peer's current
    ///     SETTINGS_INITIAL_WINDOW_SIZE. Call once when the stream is admitted, before the first reserve.
    /// </summary>
    internal void RegisterStream(int streamId)
    {
        streams[streamId] = new StreamCredit { Window = initialStreamWindow };
    }

    /// <summary>Stops tracking a stream's send window after the stream closes or is reset.</summary>
    internal void RemoveStream(int streamId)
    {
        streams.Remove(streamId);
    }

    /// <summary>
    ///     Whether the last reserve for <paramref name="streamId" /> could not obtain any credit, so the loop
    ///     paused that stream. Cleared by <see cref="Grant" /> once both windows allow sending again.
    /// </summary>
    internal bool FlowBlocked(int streamId) =>
        streams.TryGetValue(streamId, out var stream) && stream.Blocked;

    /// <summary>
    ///     Reserves as much of <paramref name="bytes" /> as both the connection window and the stream window
    ///     currently allow, without waiting (0..<paramref name="bytes" />). An unknown stream, a non-positive
    ///     request, or a window that is already exhausted returns 0. When a window runs dry the stream is
    ///     marked <see cref="FlowBlocked" />; the caller pauses its origin read interest and resumes inline
    ///     from <see cref="Grant" />.
    /// </summary>
    internal int TryReservePartial(int streamId, int bytes)
    {
        if (bytes <= 0)
            return 0;

        if (!streams.TryGetValue(streamId, out var stream))
            return 0;

        var streamAvailable = stream.Window > 0 ? stream.Window : 0;
        var connectionAvailable = connectionWindow > 0 ? connectionWindow : 0;
        var available = (int)Math.Min(Math.Min(streamAvailable, connectionAvailable), bytes);
        if (available <= 0)
        {
            stream.Blocked = true;
            return 0;
        }

        connectionWindow -= available;
        stream.Window -= available;
        stream.Blocked = available < bytes;
        return available;
    }

    /// <summary>
    ///     Applies a WINDOW_UPDATE increment (RFC 9113 §6.9.1) to the connection window
    ///     (<paramref name="streamId" /> == 0) or one stream's window, and clears <see cref="FlowBlocked" />
    ///     for the streams that now have credit on both windows. An update for an untracked stream or a
    ///     non-positive increment is ignored. Returns <c>true</c> when the update drives a window above
    ///     <see cref="MaxWindow" /> (FLOW_CONTROL_ERROR for the caller); the value is still applied so the
    ///     ledger stays consistent if only the stream is reset.
    /// </summary>
    internal bool Grant(int streamId, int increment)
    {
        if (increment <= 0)
            return false;

        if (streamId == 0)
        {
            connectionWindow += increment;
            var overflow = connectionWindow > MaxWindow;
            foreach (var stream in streams.Values)
                RefreshBlocked(stream);
            return overflow;
        }

        if (!streams.TryGetValue(streamId, out var updated))
            return false;

        updated.Window += increment;
        var streamOverflow = updated.Window > MaxWindow;
        RefreshBlocked(updated);
        return streamOverflow;
    }

    /// <summary>
    ///     Applies the peer's SETTINGS_INITIAL_WINDOW_SIZE (RFC 9113 §6.9.2): the delta from the previous
    ///     value adjusts every tracked stream window, which may drive a stream negative, and the new value
    ///     becomes the initial window for streams registered afterwards. Returns <c>true</c> if any stream
    ///     window exceeds <see cref="MaxWindow" /> (FLOW_CONTROL_ERROR).
    /// </summary>
    internal bool OnInitialWindowSizeChanged(int newValue)
    {
        var delta = (long)newValue - initialStreamWindow;
        initialStreamWindow = newValue;
        if (delta == 0)
            return false;

        var overflow = false;
        foreach (var stream in streams.Values)
        {
            stream.Window += delta;
            if (stream.Window > MaxWindow)
                overflow = true;
            RefreshBlocked(stream);
        }

        return overflow;
    }

    private void RefreshBlocked(StreamCredit stream)
    {
        if (stream.Blocked && stream.Window > 0 && connectionWindow > 0)
            stream.Blocked = false;
    }
}
