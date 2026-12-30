using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Pool of origin HTTP/2 connections for one client H2 session. Distributes newly opened client
///     streams across up to <see cref="ProxyResourceLimits.MaxOriginHttp2ConnectionsPerAuthority" />
///     origin legs (round-robin with capacity preference) and remaps stream ids so each origin
///     connection keeps an independent odd-id space and write path.
/// </summary>
internal sealed class Http2OriginRelayPool : IAsyncDisposable
{
    private readonly List<OriginLeg> legs = new();
    private readonly OriginLeg primaryLeg;
    private readonly object gate = new();
    private readonly FastStreamTable<StreamAssignment> clientToOrigin = new();
    private readonly Func<CancellationToken, Task<TcpServerConnection>> openOriginAsync;
    private readonly ProxyResourceLimits resourceLimits;
    private readonly int maxDecodedHeaderListBytes;
    private readonly ILogger logger;
    private readonly Action<Exception>? onWriterFault;
    private readonly CancellationTokenSource poolCts = new();
    private int rrCursor;
    private int disposed;
    private TaskCompletionSource<bool> legAddedSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>
    ///     Completes when <see cref="AssignStreamAsync"/> opens another origin leg, or when the pool
    ///     is disposed. The returned task also cancels with <paramref name="cancellationToken"/>.
    ///     A waiter that subscribes after the add observes the new leg via <see cref="LegCount"/>;
    ///     the signal itself is edge-triggered and swapped on every add.
    /// </summary>
    public Task WaitForLegAddedAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        if (IsDisposed)
            return Task.CompletedTask;

        var task = Volatile.Read(ref legAddedSignal).Task;
        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    private void SignalLegAdded()
    {
        var next = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref legAddedSignal, next);
        previous.TrySetResult(true);
    }

    private void CompleteLegWaiters() => Volatile.Read(ref legAddedSignal).TrySetResult(true);

    public Http2OriginRelayPool(
        TcpServerConnection primary,
        Func<CancellationToken, Task<TcpServerConnection>> openOriginAsync,
        ProxyResourceLimits resourceLimits,
        ILogger logger,
        SemaphoreSlim primaryWriteLock,
        int maxDecodedHeaderListBytes = 64 * 1024,
        Action<Exception>? onWriterFault = null)
    {
        this.openOriginAsync = openOriginAsync;
        this.resourceLimits = resourceLimits;
        this.maxDecodedHeaderListBytes = maxDecodedHeaderListBytes > 0 ? maxDecodedHeaderListBytes : 64 * 1024;
        this.logger = logger;
        this.onWriterFault = onWriterFault;
        primaryLeg = CreateLeg(primary, primaryWriteLock, ownsWriteLock: false, isPrimary: true);
        legs.Add(primaryLeg);
    }

    public int LegCount
    {
        get { lock (gate) return legs.Count; }
    }

    public OriginLeg PrimaryLeg => primaryLeg;

    public IReadOnlyList<OriginLeg> SnapshotLegs()
    {
        lock (gate) return legs.ToArray();
    }

    /// <summary>
    ///     Assigns <paramref name="clientStreamId"/> to an origin leg without opening a new connection.
    ///     Returns <see langword="false"/> when every open leg is at soft capacity and a cold open is
    ///     required (caller must use <see cref="AssignStreamAsync"/> off the frame loop).
    /// </summary>
    public bool TryAssignStreamWithoutOpen(int clientStreamId, out StreamAssignment assignment)
    {
        if (clientToOrigin.TryGetValue(clientStreamId, out assignment!))
            return true;

        OriginLeg? chosen;
        lock (gate)
        {
            chosen = PickLegUnderLock();
            if (chosen == null || NeedsNewLeg(chosen))
            {
                assignment = default!;
                return false;
            }
        }

        int originStreamId;
        lock (chosen.IdLock)
        {
            originStreamId = chosen.NextStreamId;
            chosen.NextStreamId += 2;
            chosen.ActiveStreams++;
        }

        chosen.SendFlow.RegisterStream(originStreamId);

        assignment = new StreamAssignment(chosen, originStreamId);
        if (!clientToOrigin.TryAdd(clientStreamId, assignment))
        {
            chosen.SendFlow.RemoveStream(originStreamId);
            lock (chosen.IdLock) chosen.ActiveStreams--;
            assignment = clientToOrigin[clientStreamId];
            return true;
        }

        chosen.OriginToClient[originStreamId] = clientStreamId;
        return true;
    }

    /// <summary>
    ///     Assigns <paramref name="clientStreamId"/> to an origin leg, opening a new leg when every
    ///     existing leg is at its soft capacity and the pool has room.
    /// </summary>
    public async ValueTask<StreamAssignment> AssignStreamAsync(int clientStreamId,
        CancellationToken cancellationToken)
    {
        if (TryAssignStreamWithoutOpen(clientStreamId, out var existing))
            return existing;

        OriginLeg? chosen;
        lock (gate)
        {
            chosen = PickLegUnderLock();
        }

        if (chosen == null || NeedsNewLeg(chosen))
        {
            var opened = await TryOpenLegAsync(cancellationToken).ConfigureAwait(false);
            if (opened != null)
                chosen = opened;
        }

        if (chosen == null)
        {
            lock (gate) chosen = PickLeastLoadedUnderLock();
        }

        // After a cold open (or while waiting), another racer may have assigned this stream.
        if (clientToOrigin.TryGetValue(clientStreamId, out var raced))
            return raced;

        int originStreamId;
        lock (chosen.IdLock)
        {
            originStreamId = chosen.NextStreamId;
            chosen.NextStreamId += 2;
            chosen.ActiveStreams++;
        }

        chosen.SendFlow.RegisterStream(originStreamId);

        var assignment = new StreamAssignment(chosen, originStreamId);
        if (!clientToOrigin.TryAdd(clientStreamId, assignment))
        {
            chosen.SendFlow.RemoveStream(originStreamId);
            lock (chosen.IdLock) chosen.ActiveStreams--;
            return clientToOrigin[clientStreamId];
        }

        chosen.OriginToClient[originStreamId] = clientStreamId;
        return assignment;
    }

    public bool TryGetAssignment(int clientStreamId, out StreamAssignment assignment) =>
        clientToOrigin.TryGetValue(clientStreamId, out assignment!);

    public void ReleaseStream(int clientStreamId)
    {
        if (!clientToOrigin.TryRemove(clientStreamId, out var assignment))
            return;

        assignment.Leg.OriginToClient.TryRemove(assignment.OriginStreamId, out _);
        assignment.Leg.SendFlow.RemoveStream(assignment.OriginStreamId);
        assignment.Leg.OutboundDeferred.CancelStream(assignment.OriginStreamId);
        lock (assignment.Leg.IdLock)
        {
            if (assignment.Leg.ActiveStreams > 0)
                assignment.Leg.ActiveStreams--;
        }

        RetireIfDrained(assignment.Leg);
    }

    /// <summary>Marks a draining/dead origin leg retired and drops it once no stream still maps to it.</summary>
    public void RetireLeg(OriginLeg leg)
    {
        leg.MarkDead();
        if (leg.IsPrimary)
            return;

        var removed = false;
        lock (gate)
        {
            if (Volatile.Read(ref leg.ActiveStreams) == 0 && legs.Remove(leg))
                removed = true;
        }

        if (!removed)
            return;

        _ = DisposeLegAsync(leg);
        SignalLegAdded();
    }

    private void RetireIfDrained(OriginLeg leg)
    {
        if (!leg.IsDead || leg.IsPrimary)
            return;

        var removed = false;
        lock (gate)
        {
            if (Volatile.Read(ref leg.ActiveStreams) == 0 && legs.Remove(leg))
                removed = true;
        }

        if (!removed)
            return;

        _ = DisposeLegAsync(leg);
        SignalLegAdded();
    }

    private int SoftCapPerLeg()
    {
        // Spread streams across origin legs before any single connection saturates. Dividing by
        // MaxOrigin*4 (default 16 when the cap is 4) opens additional legs under typical RPS concurrency (32–128).
        // Soft=1/2 fan-out was tried; cool re-measure showed no gain vs Soft≈8 (extra legs tax
        // cleartext connect without helping FrameWriter parallelism enough).
        return Math.Max(1, resourceLimits.MaxConcurrentStreamsPerConnection /
                           Math.Max(1, resourceLimits.MaxOriginHttp2ConnectionsPerAuthority * 4));
    }

    private bool NeedsNewLeg(OriginLeg current)
    {
        var softCap = SoftCapPerLeg();
        lock (gate)
        {
            if (CountAssignableLegsUnderLock() >= resourceLimits.MaxOriginHttp2ConnectionsPerAuthority)
                return false;
        }

        return Volatile.Read(ref current.ActiveStreams) >= softCap;
    }

    private OriginLeg? PickLegUnderLock()
    {
        if (legs.Count == 0) return null;

        var softCap = SoftCapPerLeg();
        var start = rrCursor++ % legs.Count;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[(start + i) % legs.Count];
            if (!leg.IsDraining && !leg.IsDead && leg.ActiveStreams < softCap)
                return leg;
        }

        return null;
    }

    private OriginLeg PickLeastLoadedUnderLock()
    {
        OriginLeg? best = null;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            if (leg.IsDraining || leg.IsDead)
                continue;
            if (best == null || leg.ActiveStreams < best.ActiveStreams)
                best = leg;
        }

        return best ?? legs[0];
    }

    private int CountAssignableLegsUnderLock()
    {
        var count = 0;
        for (var i = 0; i < legs.Count; i++)
            if (!legs[i].IsDraining && !legs[i].IsDead)
                count++;
        return count;
    }

    private async Task<OriginLeg?> TryOpenLegAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (CountAssignableLegsUnderLock() >= resourceLimits.MaxOriginHttp2ConnectionsPerAuthority)
                return null;
        }

        TcpServerConnection? connection = null;
        try
        {
            connection = await openOriginAsync(cancellationToken).ConfigureAwait(false);
            connection.Http2SessionStarted = true;
            await connection.Stream.WriteAsync(Http2Helper.ConnectionPreface.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            await Http2Helper.SendHttp2ClientConnectionStartupAsync(connection.Stream, cancellationToken,
                    maxDecodedHeaderListBytes).ConfigureAwait(false);

            var writeLock = new SemaphoreSlim(1, 1);
            var leg = CreateLeg(connection, writeLock, ownsWriteLock: true, isPrimary: false);
            lock (gate)
            {
                if (CountAssignableLegsUnderLock() >= resourceLimits.MaxOriginHttp2ConnectionsPerAuthority)
                {
                    _ = DisposeLegAsync(leg);
                    return PickLeastLoadedUnderLock();
                }

                legs.Add(leg);
            }

            // Outside the gate so a waiter that takes the same lock cannot run inline under it.
            SignalLegAdded();
            return leg;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to open additional origin HTTP/2 connection for multi-leg relay");
            if (connection != null)
            {
                try { connection.Dispose(); }
                catch { /* ignore */ }
            }

            return null;
        }
    }

    private OriginLeg CreateLeg(TcpServerConnection connection, SemaphoreSlim writeLock, bool ownsWriteLock,
        bool isPrimary)
    {
        var writer = new Http2FrameWriter(connection.Stream, writeLock);
        if (onWriterFault != null)
            writer.AttachFaultHandler(onWriterFault);
        return new OriginLeg(connection, writer, writeLock, ownsWriteLock,
            resourceLimits.MaxDeferredOutboundBytesPerStream, resourceLimits.Http2WindowUpdateTimeoutSeconds,
            isPrimary);
    }

    private static async Task DisposeLegAsync(OriginLeg leg)
    {
        try { await leg.Writer.DisposeAsync().ConfigureAwait(false); }
        catch { /* ignore */ }
        try { leg.Connection.Dispose(); }
        catch { /* ignore */ }
        if (leg.OwnsWriteLock)
        {
            try { leg.WriteLock.Dispose(); }
            catch { /* ignore */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        CompleteLegWaiters();

        try { await poolCts.CancelAsync(); }
        catch { /* ignore */ }

        OriginLeg[] snapshot;
        lock (gate) snapshot = legs.ToArray();
        foreach (var leg in snapshot)
            await DisposeLegAsync(leg).ConfigureAwait(false);

        poolCts.Dispose();
    }

    internal sealed class OriginLeg
    {
        private int draining;
        private int dead;
        private int faulted;
        private int goAwayReceived;
        private int goAwayLastStreamId = int.MaxValue;
        private int goAwayErrorCode;

        public OriginLeg(TcpServerConnection connection, Http2FrameWriter writer, SemaphoreSlim writeLock,
            bool ownsWriteLock, int maxDeferredBytesPerStream = 0, int windowUpdateTimeoutSeconds = 0,
            bool isPrimary = false)
        {
            IsPrimary = isPrimary;
            Connection = connection;
            Writer = writer;
            Stream = connection.Stream;
            WriteLock = writeLock;
            OwnsWriteLock = ownsWriteLock;
            NextStreamId = 1;
            SendFlow = new Http2FlowController(windowUpdateTimeoutSeconds > 0
                ? TimeSpan.FromSeconds(windowUpdateTimeoutSeconds)
                : null);
            OutboundDeferred = new Http2DeferredOutboundData(maxDeferredBytesPerStream > 0
                ? maxDeferredBytesPerStream
                : Http2DeferredOutboundData.HardMaxDeferredBytesPerStream);
        }

        public TcpServerConnection Connection { get; }
        public Stream Stream { get; }
        public Http2FrameWriter Writer { get; }
        public SemaphoreSlim WriteLock { get; }
        public bool OwnsWriteLock { get; }
        public bool IsPrimary { get; }
        public bool IsDraining => Volatile.Read(ref draining) != 0;
        public bool IsDead => Volatile.Read(ref dead) != 0;
        public bool IsFaulted => Volatile.Read(ref faulted) != 0;
        public bool ReceivedGoAway => Volatile.Read(ref goAwayReceived) != 0;
        public int GoAwayLastStreamId => Volatile.Read(ref goAwayLastStreamId);
        public int GoAwayErrorCode => Volatile.Read(ref goAwayErrorCode);

        public void MarkFaulted()
        {
            Volatile.Write(ref faulted, 1);
        }

        public void MarkGoingAway(int lastStreamId, int errorCode)
        {
            int current;
            while (lastStreamId < (current = Volatile.Read(ref goAwayLastStreamId)))
            {
                if (Interlocked.CompareExchange(ref goAwayLastStreamId, lastStreamId, current) == current)
                    break;
            }

            Volatile.Write(ref goAwayErrorCode, errorCode);
            Volatile.Write(ref draining, 1);
            Volatile.Write(ref goAwayReceived, 1);
        }

        public void MarkDead()
        {
            Volatile.Write(ref draining, 1);
            Volatile.Write(ref dead, 1);
        }

        public object IdLock { get; } = new();
        public int NextStreamId;
        public int ActiveStreams;
        public FastStreamTable<int> OriginToClient { get; } = new();
        public Http2FlowController SendFlow { get; }
        /// <summary>DATA waiting on <see cref="SendFlow" /> so the client frame loop never parks.</summary>
        public Http2DeferredOutboundData OutboundDeferred { get; }
        public Http2Settings Settings { get; } = new();
        public int InitialWindowUpdateSent;
    }

    internal readonly struct StreamAssignment
    {
        public StreamAssignment(OriginLeg leg, int originStreamId)
        {
            Leg = leg;
            OriginStreamId = originStreamId;
        }

        public OriginLeg Leg { get; }
        public int OriginStreamId { get; }
    }
}
