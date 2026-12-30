using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Tracks the SEND-side flow-control window (connection window + one window per open stream) that
///     constrains how many DATA-frame octets the proxy may write toward one peer on one leg of the relay
///     (RFC 7540 §6.9). One instance governs writes toward a single peer; <see cref="ReserveAsync" /> must
///     be awaited (and will suspend, honoring cancellation, if the window is temporarily exhausted) before
///     each outbound DATA frame's payload is written, for every source of outbound DATA on that leg -
///     plain pass-through relay, a resized/rewritten body-write-hook frame, a fully buffered
///     <c>SendBody</c>, and a synthetic <c>RespondStreaming</c>/<c>Respond</c> body alike - so no write path
///     can silently bypass flow control.
///     <para>
///         Fed from two sources, both driven by frames read from that same peer: inbound WINDOW_UPDATE
///         frames (<see cref="OnWindowUpdate" />) and the peer's own SETTINGS_INITIAL_WINDOW_SIZE
///         (<see cref="OnInitialWindowSizeChanged" />), which retroactively adjusts every currently open
///         stream's window by the delta (RFC 7540 §6.9.2) and may drive a stream's window negative - callers
///         must still wait, per spec, until it becomes non-negative again before sending more on that stream.
///     </para>
///     <para>
///         The corresponding *receive*-side credit the proxy grants back to that same peer is not fully
///         modeled by this type. <c>Http2Helper.CopyHttp2FrameAsync</c> batches WINDOW_UPDATE grants at
///         half the 2 MiB receive buffer threshold (<c>ReceiveCreditBatchThreshold</c>) and defers the
///         client WINDOW_UPDATE until after SETTINGS is exchanged, so upstream senders are not starved.
///     </para>
/// </summary>
internal sealed class Http2FlowController
{
    private readonly object gate = new();
    private readonly Dictionary<int, long> streamWindows = new();
    private long connectionWindow = InitialConnectionWindow;
    private int initialStreamWindow = InitialConnectionWindow;
    private readonly TimeSpan reservationTimeout;

    /// <summary>
    ///     Suspended <see cref="ReserveAsync" /> callers, one node each. Signalling a node never allocates:
    ///     the node itself is reused from <see cref="spareWaiters" /> and only its
    ///     <see cref="ManualResetValueTaskSourceCore{T}" /> version advances, replacing the old design that
    ///     rented a fresh <see cref="TaskCompletionSource{TResult}" /> on every inbound WINDOW_UPDATE even
    ///     when no one was waiting. Both lists are guarded by <see cref="gate" />.
    /// </summary>
    private readonly List<CreditWaiter> pendingWaiters = new();
    private readonly Stack<CreditWaiter> spareWaiters = new();

    /// <summary>Waiter nodes allocated for suspended reservations (tests assert they are reused, not re-rented).</summary>
    internal int WaiterAllocations { get; private set; }

    internal Http2FlowController(TimeSpan? reservationTimeout = null)
    {
        this.reservationTimeout = reservationTimeout is { } configured && configured > TimeSpan.Zero
            ? configured
            : ReservationTimeout;
    }

    /// <summary>RFC 7540 §6.9.2 default initial flow-control window size for both the connection and every stream.</summary>
    internal const int InitialConnectionWindow = 65535;

    /// <summary>
    ///     Smallest DATA payload this proxy will emit just to fit a short send window. Below this, the
    ///     caller waits for a full frame instead of spraying tiny frames. 4 KiB is large enough to avoid
    ///     a frame storm and small enough to use the 16,383 bytes left after three 16 KiB frames in a
    ///     65,535-byte window.
    /// </summary>
    internal const int PartialDataFrameFloor = 4096;

    /// <summary>RFC 7540 §6.9.1 - a flow-control window (connection or stream) must never exceed this value.</summary>
    internal const long MaxWindow = int.MaxValue; // 2^31 - 1

    /// <summary>
    ///     Upper bound on how long <see cref="ReserveAsync" /> will wait for flow-control credit before
    ///     giving up. Without this, a peer that stops sending WINDOW_UPDATE (deliberately, or because it
    ///     has itself stalled/died in a way that never reaches this relay's disconnect detection) leaves the
    ///     writer task - and the stream it belongs to - suspended for the lifetime of the connection.
    /// </summary>
    internal static readonly TimeSpan ReservationTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     Begins tracking a per-stream send window, initialized to the peer's current
    ///     SETTINGS_INITIAL_WINDOW_SIZE. Must be called once when a stream is opened, before the first
    ///     <see cref="ReserveAsync" /> call for it.
    /// </summary>
    public void RegisterStream(int streamId)
    {
        lock (gate)
        {
            streamWindows[streamId] = initialStreamWindow;
        }
    }

    /// <summary>Stops tracking a stream's send window once it is closed (RST_STREAM or both sides END_STREAM).</summary>
    public void RemoveStream(int streamId)
    {
        lock (gate)
        {
            streamWindows.Remove(streamId);
        }
    }

    /// <summary>
    ///     Applies the peer's SETTINGS_INITIAL_WINDOW_SIZE (RFC 7540 §6.9.2): the delta from the previous
    ///     value is applied to every currently tracked stream window (which may drive some negative - that
    ///     is valid and callers must simply keep waiting), and the new value becomes the initial window for
    ///     streams registered after this point. Returns <c>true</c> if any stream window would exceed
    ///     <see cref="MaxWindow"/> (FLOW_CONTROL_ERROR).
    /// </summary>
    public bool OnInitialWindowSizeChanged(int newValue)
    {
        CreditWaiter[]? woken;
        bool overflow;
        lock (gate)
        {
            var delta = (long)newValue - initialStreamWindow;
            initialStreamWindow = newValue;
            overflow = false;
            if (delta != 0)
            {
                var streamIds = new List<int>(streamWindows.Keys);
                foreach (var id in streamIds)
                {
                    var updated = streamWindows[id] + delta;
                    streamWindows[id] = updated;
                    if (updated > MaxWindow)
                        overflow = true;
                }
            }

            woken = TakePendingWaitersNoLock();
        }

        SignalWaiters(woken);
        return overflow;
    }

    /// <summary>
    ///     Applies an inbound WINDOW_UPDATE increment (RFC 7540 §6.9.1) to the connection window
    ///     (<paramref name="streamId" /> == 0) or a stream window. An update for a stream that is not (or no
    ///     longer) tracked is ignored, matching the RFC's allowance for WINDOW_UPDATE racing a stream's
    ///     closure. Returns <c>true</c> if the increment would drive the affected window above
    ///     <see cref="MaxWindow" /> (2^31-1) - a FLOW_CONTROL_ERROR the caller must terminate the stream (or
    ///     connection, for <paramref name="streamId" /> == 0) for; the window itself is still updated in
    ///     that case so it reflects a consistent (even if now-invalid) value if the connection is a
    ///     stream-level error and the connection continues.
    /// </summary>
    public bool OnWindowUpdate(int streamId, int increment)
    {
        CreditWaiter[]? woken;
        bool overflow;
        lock (gate)
        {
            if (streamId == 0)
            {
                connectionWindow += increment;
                overflow = connectionWindow > MaxWindow;
            }
            else if (streamWindows.TryGetValue(streamId, out var current))
            {
                var updated = current + increment;
                streamWindows[streamId] = updated;
                overflow = updated > MaxWindow;
            }
            else
            {
                overflow = false;
            }

            woken = TakePendingWaitersNoLock();
        }

        SignalWaiters(woken);
        return overflow;
    }

    /// <summary>
    ///     Read-only snapshot of send credit: the minimum of the connection window and the stream window,
    ///     clamped at zero. Does not reserve. An unknown stream returns 0. The value can be stale by the
    ///     time the caller reserves — <see cref="TryReserve"/> / <see cref="ReserveAsync"/> stay the arbiter.
    /// </summary>
    public int AvailableSendCredit(int streamId)
    {
        lock (gate)
        {
            if (!streamWindows.TryGetValue(streamId, out var streamWindow))
                return 0;

            var available = Math.Min(connectionWindow, streamWindow);
            if (available <= 0)
                return 0;
            if (available > int.MaxValue)
                return int.MaxValue;
            return (int)available;
        }
    }

    /// <summary>
    ///     How many payload bytes to read for the next DATA frame. A full frame when credit covers it,
    ///     or when credit is below <see cref="PartialDataFrameFloor"/> (the caller then waits in
    ///     <see cref="ReserveAsync"/>). When credit is at least that floor and short of a full frame,
    ///     returns the credit so the frame is not parked for a few bytes. DATA shorter than
    ///     MAX_FRAME_SIZE is valid (RFC 9113 §4.1).
    /// </summary>
    internal static int SelectDataPayloadCap(int maxFrameSize, long remaining, int availableCredit)
    {
        if (maxFrameSize <= 0)
            maxFrameSize = 16384;
        if (remaining <= 0)
            return 0;

        var cap = remaining >= maxFrameSize ? maxFrameSize : (int)remaining;
        if (availableCredit >= PartialDataFrameFloor && availableCredit < cap)
        {
            // A sub-frame that still leaves a scrap of window trains the peer onto tiny WINDOW_UPDATE
            // increments: it echoes the short frame, the window never re-aligns, and every later frame is
            // short too. Once the window holds several frames' worth of credit the sender is better off
            // waiting for the next update and emitting one full frame, so the cap stays at the full frame
            // and ReserveAsync parks instead.
            if (availableCredit >= 3 * PartialDataFrameFloor)
                return cap;
            return availableCredit;
        }

        return cap;
    }

    /// <summary>
    ///     Non-blocking variant of <see cref="ReserveAsync"/>. Returns <c>false</c> when credit is
    ///     insufficient instead of waiting. Used to keep HEADERS + first DATA under one write lock
    ///     when the peer window already has room. Does not register unknown streams: a DATA path
    ///     that races <see cref="RemoveStream"/> must not leak a window entry or consume connection credit.
    /// </summary>
    /// <summary>Streams currently registered on this send window. Tests use this to see a bodiless skip.</summary>
    internal int TrackedStreamCount
    {
        get
        {
            lock (gate)
                return streamWindows.Count;
        }
    }

    /// <summary>
    ///     Reserves connection-window credit for a response that fits the peer's initial stream window
    ///     without inserting a per-stream entry. Returns false when the body is larger than that window
    ///     or the connection window is short; the caller then registers the stream and reserves normally.
    /// </summary>
    internal bool TryReserveEphemeral(int bytes)
    {
        if (bytes <= 0)
            return true;

        lock (gate)
        {
            if (bytes > initialStreamWindow || connectionWindow < bytes)
                return false;

            connectionWindow -= bytes;
            return true;
        }
    }

    public bool TryReserve(int streamId, int bytes)
    {
        if (bytes <= 0) return true;

        lock (gate)
        {
            if (!streamWindows.TryGetValue(streamId, out var streamWindow))
                return false;

            if (connectionWindow < bytes || streamWindow < bytes)
                return false;

            connectionWindow -= bytes;
            streamWindows[streamId] = streamWindow - bytes;
            return true;
        }
    }

    /// <summary>
    ///     Non-blocking reserve of as many of <paramref name="bytes" /> as currently fit in both the
    ///     connection window and the stream window (Kestrel <c>CheckStreamWindow</c> shape). Returns the
    ///     reserved count (0..<paramref name="bytes" />); never waits. Used by the compressed-relay DATA
    ///     path so a short client window cannot park the shared origin frame reader. A remainder below
    ///     <see cref="PartialDataFrameFloor"/> is left unspent so the peer is not trained onto tiny frames.
    ///     Unknown streams yield 0 (same race-safe contract as <see cref="TryReserve"/>).
    /// </summary>
    public int TryReservePartial(int streamId, int bytes)
    {
        if (bytes <= 0) return 0;

        lock (gate)
        {
            if (!streamWindows.TryGetValue(streamId, out var streamWindow))
                return 0;

            var streamAvail = streamWindow > 0 ? streamWindow : 0;
            var connAvail = connectionWindow > 0 ? connectionWindow : 0;
            var available = (int)Math.Min(Math.Min(streamAvail, connAvail), bytes);
            if (available <= 0)
                return 0;

            // A scrap of credit (the RFC 65535 window's 16383-byte tail is fine; a 1-byte tail is not)
            // must not go out as its own DATA frame. The peer echoes that size on WINDOW_UPDATE and the
            // stream never returns to full frames. Leave the scrap in the window until a later update
            // covers the frame or reaches PartialDataFrameFloor. Peers that advertise an initial stream
            // window below the floor are exempt: every frame would otherwise park forever.
            if (available < bytes && available < PartialDataFrameFloor
                && initialStreamWindow >= PartialDataFrameFloor)
                return 0;

            connectionWindow -= available;
            streamWindows[streamId] = streamWindow - available;
            return available;
        }
    }

    /// <summary>
    ///     Waits until both the connection window and the given stream's window have at least
    ///     <paramref name="bytes" /> of credit, then atomically reserves (decrements) both. Must be called
    ///     with the exact on-wire payload length of the DATA frame that is about to be written, before it is
    ///     written, for every outbound DATA frame on the leg this controller governs.
    /// </summary>
    public ValueTask ReserveAsync(int streamId, int bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0) return default;

        // Prefer non-blocking reserve when the peer window already has room (typical after
        // SETTINGS / WINDOW_UPDATE); avoid a Task/state-machine alloc per DATA frame.
        if (TryReserve(streamId, bytes))
            return default;

        return ReserveSlowAsync(streamId, bytes, cancellationToken);
    }

    private async ValueTask ReserveSlowAsync(int streamId, int bytes, CancellationToken cancellationToken)
    {
        var waiter = RentWaiter();
        // True while the node is neither in the pending list nor awaited, so the pool can take it back.
        var recyclable = true;
        try
        {
            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new TaskCanceledException(
                        "HTTP/2 flow-control reservation was cancelled.", null, cancellationToken);
                }

                short version;
                long generation;
                lock (gate)
                {
                    if (!streamWindows.TryGetValue(streamId, out var streamWindow))
                    {
                        // defensive: a stream that was never registered (e.g. a synthetic/promise edge case)
                        // is treated as having the current initial window rather than failing the write.
                        streamWindow = initialStreamWindow;
                        streamWindows[streamId] = streamWindow;
                    }

                    if (connectionWindow >= bytes && streamWindow >= bytes)
                    {
                        connectionWindow -= bytes;
                        streamWindows[streamId] = streamWindow - bytes;
                        return;
                    }

                    // Register inside the gate: a WINDOW_UPDATE that landed between the credit check and
                    // the suspension would otherwise signal nobody, parking this caller for the whole
                    // reservation timeout (lost wakeup). Every registered node is signalled on a credit
                    // event, and a node that still cannot be served re-registers from this loop.
                    version = waiter.Reset();
                    generation = waiter.Generation;
                    pendingWaiters.Add(waiter);
                    recyclable = false;
                }

                // Await the pooled source directly (no Task or WaitAsync allocation). Cancellation and
                // timeout fail the source after checking the generation captured for this park, so an
                // in-flight callback from an earlier wait cannot fail a reused waiter.
                using var park = new WaiterPark(this, waiter, generation, reservationTimeout, cancellationToken);
                try
                {
                    await new ValueTask<bool>(waiter, version).ConfigureAwait(false);
                    // The waker dropped this node from the pending list before signalling it.
                    recyclable = true;
                }
                catch (TimeoutException)
                {
                    AbandonWaiter(waiter);
                    ProxyLog.LimitExceeded(ProxyDiagnostics.Logger, LimitId.Http2WindowUpdate, PolicyMode.Enforce,
                        (long)reservationTimeout.TotalSeconds, (long)reservationTimeout.TotalSeconds, "stream reset");
                    throw new TimeoutException(
                        $"HTTP/2 flow-control reservation for stream {streamId} timed out after {reservationTimeout} " +
                        "waiting for WINDOW_UPDATE credit from the peer.");
                }
                catch
                {
                    // The abandoned node is never pooled: a waker racing this exit could still be about to
                    // signal it, and a recycled node must never receive a stale signal.
                    AbandonWaiter(waiter);
                    throw;
                }
            }
        }
        finally
        {
            if (recyclable)
            {
                lock (gate)
                    spareWaiters.Push(waiter);
            }
        }
    }

    /// <summary>Drops <paramref name="waiter" /> from the pending list after an abandoned wait.</summary>
    private void AbandonWaiter(CreditWaiter waiter)
    {
        lock (gate)
            pendingWaiters.Remove(waiter);
    }

    private CreditWaiter RentWaiter()
    {
        lock (gate)
        {
            if (spareWaiters.Count > 0)
                return spareWaiters.Pop();

            WaiterAllocations++;
        }

        return new CreditWaiter();
    }

    private CreditWaiter[]? TakePendingWaitersNoLock()
    {
        if (pendingWaiters.Count == 0)
            return null;

        // Detach the waiters under the gate; the caller signals them after releasing it.
        var woken = pendingWaiters.ToArray();
        pendingWaiters.Clear();
        return woken;
    }

    private static void SignalWaiters(CreditWaiter[]? woken)
    {
        if (woken is null)
            return;

        // Each waiter that still cannot reserve re-registers from its own loop. No TaskCompletionSource
        // is allocated per credit event, and the continuations run asynchronously off the frame reader.
        for (var i = 0; i < woken.Length; i++)
            woken[i].Signal();
    }

    /// <summary>
    ///     Fails a parked waiter with <paramref name="exception" /> only when it is still the live generation
    ///     in the pending list. A stale cancellation or timer callback that lands after a signal (or after the
    ///     node was reused for a later park) therefore cannot complete or poison the reused waiter.
    /// </summary>
    private void FailParked(CreditWaiter waiter, long generation, Exception exception)
    {
        lock (gate)
        {
            if (waiter.Generation != generation || !pendingWaiters.Remove(waiter))
                return;

            waiter.Fail(exception);
        }
    }

    /// <summary>
    ///     Per-park cancellation and timeout registration. Captures the park generation so callbacks from an
    ///     earlier park can never fail a reused <see cref="CreditWaiter" />.
    /// </summary>
    private sealed class WaiterPark : IDisposable
    {
        private readonly Http2FlowController controller;
        private readonly CreditWaiter waiter;
        private readonly long generation;
        private readonly CancellationToken cancellationToken;
        private readonly Timer timeoutTimer;
        private readonly CancellationTokenRegistration cancellationRegistration;

        public WaiterPark(Http2FlowController controller, CreditWaiter waiter, long generation,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            this.controller = controller;
            this.waiter = waiter;
            this.generation = generation;
            this.cancellationToken = cancellationToken;
            timeoutTimer = new Timer(static state => ((WaiterPark)state!).OnTimeout(), this,
                timeout, Timeout.InfiniteTimeSpan);
            cancellationRegistration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(static state => ((WaiterPark)state!).OnCancelled(), this)
                : default;
        }

        public void Dispose()
        {
            timeoutTimer.Dispose();
            cancellationRegistration.Dispose();
        }

        private void OnTimeout() =>
            controller.FailParked(waiter, generation, new TimeoutException());

        private void OnCancelled() =>
            controller.FailParked(waiter, generation,
                new TaskCanceledException("HTTP/2 flow-control reservation was cancelled.", null, cancellationToken));
    }

    /// <summary>
    ///     One suspended reservation. Its core is reset before each registration, so the node returns to
    ///     <see cref="spareWaiters" /> and is reused instead of a
    ///     <see cref="TaskCompletionSource{TResult}" /> being rented on every credit event.
    /// </summary>
    private sealed class CreditWaiter : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> core;
        private long generation;

        public CreditWaiter() => core.RunContinuationsAsynchronously = true;

        public long Generation => generation;

        public short Reset()
        {
            generation++;
            core.Reset();
            return core.Version;
        }

        public void Signal() => core.SetResult(true);

        public void Fail(Exception exception) => core.SetException(exception);

        public bool GetResult(short token) => core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => core.OnCompleted(continuation, state, token, flags);
    }
}
