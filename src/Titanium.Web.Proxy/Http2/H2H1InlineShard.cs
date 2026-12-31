using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Owns the <see cref="H2H1InlineLoop" /> instances pinned to one epoll shard. <see cref="OfferTls" /> takes a
///     detached client descriptor and TLS protector pair and returns true only when the shard can take the
///     connection; every descriptor (client, origin, and in-flight origin dial) is mapped back to its loop, and
///     <see cref="ApplyInterest" /> translates the loop's <see cref="H2H1InlineInterest" /> bits into level-triggered
///     epoll interest for both descriptors. The shard never blocks and never awaits: events are dispatched to the
///     loop's state machine and dial deadlines are swept on the same timeout tick, capped at 1000 ms by
///     <see cref="H2H1InlineDialSweep" />.
/// </summary>
internal sealed class H2H1InlineShard : IDisposable
{
    private sealed class Slot
    {
        internal Slot(int client)
        {
            Client = client;
        }

        internal int Client { get; }

        internal readonly HashSet<int> Origins = new();

        internal readonly HashSet<int> Dials = new();

        internal readonly HashSet<int> Registered = new();

        internal H2H1InlineLoop? Loop;

        internal H2H1InlineOriginDial? TrackedDial;
    }

    private readonly struct OriginTlsCompletion
    {
        internal OriginTlsCompletion(Slot slot, int requestId, H2H1InlineOriginTlsDialResult result)
        {
            Slot = slot;
            RequestId = requestId;
            Result = result;
        }

        internal Slot Slot { get; }

        internal int RequestId { get; }

        internal H2H1InlineOriginTlsDialResult Result { get; }
    }

    private sealed class TrackedOriginDialOps : IH2H1InlineOriginDialOps
    {
        private readonly H2H1InlineShard shard;
        private readonly Slot slot;
        private readonly IH2H1InlineOriginDialOps inner;

        internal TrackedOriginDialOps(H2H1InlineShard shard, Slot slot, IH2H1InlineOriginDialOps inner)
        {
            this.shard = shard;
            this.slot = slot;
            this.inner = inner;
        }

        public int CreateSocket()
        {
            var descriptor = inner.CreateSocket();
            if (descriptor >= 0)
                shard.TrackDialCreated(slot, descriptor);
            return descriptor;
        }

        public bool SetNonBlocking(int descriptor) => inner.SetNonBlocking(descriptor);

        public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error) =>
            inner.Connect(descriptor, address, out error);

        public bool ArmWrite(int descriptor)
        {
            var armed = inner.ArmWrite(descriptor);
            if (armed)
                shard.TrackDialArmed(slot, descriptor);
            return armed;
        }

        public bool TryGetSocketError(int descriptor, out int error) =>
            inner.TryGetSocketError(descriptor, out error);

        public void Close(int descriptor)
        {
            shard.UntrackDescriptor(slot, descriptor);
            inner.Close(descriptor);
        }
    }

    private readonly IH2H1InlineShardOps ops;
    private readonly byte[] originAddress;
    private readonly Func<int, H1InlineTlsHandoff, IH2H1InlineDownstreamLeg>? downstreamLegFactory;
    private readonly Func<int, IH2H1InlineOriginLeg>? originLegFactory;
    private readonly Func<int, H1InlineOriginTlsHandoff, IH2H1InlineOriginLeg>? originTlsLegFactory;
    private readonly IH2H1InlineOriginDialOps? dialOpsOverride;
    private readonly bool originTls;
    private readonly IH2H1InlineOriginTlsDialer? originTlsDialer;
    private readonly ConcurrentQueue<OriginTlsCompletion> originTlsCompletions = new();
    private readonly int wakeDescriptor;
    private readonly int connectTimeoutMilliseconds;
    private readonly int maxConnections;
    private readonly Func<long> nowMilliseconds;
    private readonly H2H1InlineDialSweep sweep = new();
    private readonly H2H1InlineOriginPool originPool;
    private readonly List<H2H1InlineOriginInterest> originInterestScratch = new();
    private readonly List<int> dialScratch = new();
    private readonly List<int> staleScratch = new();
    private readonly List<Slot> slots = new();
    private readonly Dictionary<int, Slot> byDescriptor = new();
    private readonly Action? onConnectionClosed;
    private readonly object gate = new();
    private bool disposed;
    private bool originHandoffPending;

    internal H2H1InlineShard(
        IH2H1InlineShardOps ops,
        byte[] originAddress,
        Func<int, H1InlineTlsHandoff, IH2H1InlineDownstreamLeg>? downstreamLegFactory = null,
        Func<int, IH2H1InlineOriginLeg>? originLegFactory = null,
        IH2H1InlineOriginDialOps? dialOps = null,
        int connectTimeoutMilliseconds = 10_000,
        int maxConnections = 1024,
        Func<long>? nowMilliseconds = null,
        int originPoolCapacity = H2H1InlineOriginPool.DefaultCapacity,
        Action? onConnectionClosed = null,
        bool originTls = false,
        IH2H1InlineOriginTlsDialer? originTlsDialer = null,
        Func<int, H1InlineOriginTlsHandoff, IH2H1InlineOriginLeg>? originTlsLegFactory = null)
    {
        this.ops = ops ?? throw new ArgumentNullException(nameof(ops));
        this.originAddress = originAddress ?? throw new ArgumentNullException(nameof(originAddress));
        this.downstreamLegFactory = downstreamLegFactory;
        this.originLegFactory = originLegFactory;
        this.originTlsLegFactory = originTlsLegFactory;
        dialOpsOverride = dialOps;
        this.originTls = originTls;
        this.originTlsDialer = originTlsDialer;
        this.connectTimeoutMilliseconds = connectTimeoutMilliseconds;
        this.maxConnections = maxConnections;
        this.nowMilliseconds = nowMilliseconds ?? ReadClock;
        this.onConnectionClosed = onConnectionClosed;
        wakeDescriptor = ops.CreateWake();
        originPool = new H2H1InlineOriginPool(originPoolCapacity, descriptor =>
        {
            byDescriptor.Remove(descriptor);
            this.ops.Close(descriptor);
        });
        originPool.DescriptorReturned = descriptor =>
        {
            if (byDescriptor.TryGetValue(descriptor, out var mapped))
                UntrackDescriptor(mapped, descriptor);
            byDescriptor.Remove(descriptor);
        };
        originPool.HandoffMade = () =>
        {
            originHandoffPending = true;
            if (!disposed)
                Wake();
        };
    }

    private static long ReadClock() => Environment.TickCount64;

    /// <summary>Signals the shard wake event so the epoll wait returns immediately.</summary>
    internal void Wake()
    {
        if (wakeDescriptor >= 0)
            ops.Wake(wakeDescriptor);
    }

    /// <summary>Number of active loops owned by this shard.</summary>
    internal int Count
    {
        get
        {
            lock (gate)
            {
                return slots.Count;
            }
        }
    }

    /// <summary>Loops currently owned by this shard (snapshot for tests and drain sweeps).</summary>
    internal IReadOnlyList<H2H1InlineLoop> Loops
    {
        get
        {
            lock (gate)
            {
                var result = new List<H2H1InlineLoop>(slots.Count);
                for (var i = 0; i < slots.Count; i++)
                {
                    var loop = slots[i].Loop;
                    if (loop is not null)
                        result.Add(loop);
                }

                return result;
            }
        }
    }

    /// <summary>
    ///     Accepts a detached client descriptor and TLS protector pair. Returns false when the shard is disposed, the
    ///     descriptor is invalid or already owned, the connection table is full, the TLS read-ahead exceeds the inline
    ///     buffer, or epoll registration fails; on false the caller keeps the connection on the session path.
    /// </summary>
    internal bool OfferTls(int clientDescriptor, H1InlineTlsHandoff handoff)
    {
        lock (gate)
        {
            var offered = OfferTlsCore(clientDescriptor, handoff);
            ApplyPendingHandoffs();
            return offered;
        }
    }

    private bool OfferTlsCore(int clientDescriptor, H1InlineTlsHandoff handoff)
    {
        if (disposed || clientDescriptor < 0 || slots.Count >= maxConnections)
            return false;

        if (byDescriptor.ContainsKey(clientDescriptor))
            return false;

        if (handoff is null || handoff.Keys.Read is null || handoff.Keys.Write is null)
            return false;

        if (handoff.Ciphertext.Length > H2H1InlineConnectionState.BufferBytes
            || handoff.Plaintext.Length > H2H1InlineConnectionState.BufferBytes)
            return false;

        if (OperatingSystem.IsLinux())
            H1InlineNative.PrepareDescriptor(clientDescriptor);

        var slot = new Slot(clientDescriptor);
        H2H1InlineLoop? loop = null;
        try
        {
            var downstream = downstreamLegFactory is not null
                ? downstreamLegFactory(clientDescriptor, handoff)
                : new H2H1InlineClientTlsLeg(clientDescriptor, handoff, ops);

            var dialOpsInner = dialOpsOverride
                ?? new H2H1InlineLinuxOriginDialOps(fd => ops.Register(fd, LinuxEpollNative.EpollOut));
            var dialOps = new TrackedOriginDialOps(this, slot, dialOpsInner);

            IH2H1InlineOriginLeg CreateOrigin(int descriptor)
            {
                if (byDescriptor.TryGetValue(descriptor, out var mapped) && !ReferenceEquals(mapped, slot))
                    DetachStaleDescriptorOwner(descriptor);
                slot.Dials.Remove(descriptor);
                slot.Origins.Add(descriptor);
                byDescriptor[descriptor] = slot;
                return originLegFactory is not null
                    ? originLegFactory(descriptor)
                    : new H2H1InlineSocketOriginLeg(descriptor, ops);
            }

            Func<int, H1InlineOriginTlsHandoff, IH2H1InlineOriginLeg>? tlsLegFactory = originTls
                ? originTlsLegFactory ?? ((descriptor, handoff) =>
                {
                    if (OperatingSystem.IsLinux())
                        H1InlineNative.PrepareDescriptor(descriptor);
                    DetachStaleDescriptorOwner(descriptor);
                    slot.Dials.Remove(descriptor);
                    slot.Origins.Add(descriptor);
                    byDescriptor[descriptor] = slot;
                    return new H2H1InlineOriginTlsLeg(descriptor, handoff, ops);
                })
                : originTlsLegFactory;

            Func<int, Action<H2H1InlineOriginTlsDialResult>, bool>? startTlsDial =
                originTls && originTlsDialer is not null
                    ? (requestId, _) =>
                    {
                        originTlsDialer.Start(requestId, result => EnqueueOriginTlsCompletion(slot, requestId, result));
                        return true;
                    }
                    : null;

            loop = new H2H1InlineLoop(
                downstream,
                dialOps,
                originAddress,
                CreateOrigin,
                connectTimeoutMilliseconds,
                nowMilliseconds,
                originPool: originPool,
                originTls: originTls,
                startOriginTlsDial: startTlsDial,
                originTlsLegFactory: tlsLegFactory,
                closeDescriptor: descriptor => ops.Close(descriptor));
            slot.Loop = loop;
            slots.Add(slot);
            byDescriptor[clientDescriptor] = slot;

            if (!ops.Register(clientDescriptor, LinuxEpollNative.EpollIn))
            {
                RemoveSlot(slot, notify: false);
                return false;
            }

            slot.Registered.Add(clientDescriptor);
            if (handoff.Plaintext.Length > 0 || handoff.Ciphertext.Length > 0)
            {
                try
                {
                    loop.OnDownstreamReadable();
                    TrackDial(slot);
                    if (loop.State == H2H1InlineLoopState.Failed)
                    {
                        RemoveSlot(slot);
                        return true;
                    }
                }
                catch (Exception)
                {
                    RemoveSlot(slot);
                    return true;
                }
            }

            ApplyInterest(slot);
            if (slots.Count == 1)
                Wake();
            return true;
        }
        catch (Exception)
        {
            if (slot.Loop is not null)
            {
                RemoveSlot(slot, notify: false);
            }
            else
            {
                if (slots.Remove(slot))
                    byDescriptor.Remove(clientDescriptor);
                loop?.Dispose();
            }

            return false;
        }
    }

    /// <summary>Dispatches one epoll readiness event to the loop owning <paramref name="descriptor" />.</summary>
    internal void Dispatch(int descriptor, bool read, bool write)
    {
        lock (gate)
        {
            DispatchCore(descriptor, read, write);
        }
    }

    private void EnqueueOriginTlsCompletion(Slot slot, int requestId, H2H1InlineOriginTlsDialResult result)
    {
        lock (gate)
        {
            if (disposed)
            {
                result.DisposeLate(descriptor => ops.Close(descriptor));
                return;
            }

            originTlsCompletions.Enqueue(new OriginTlsCompletion(slot, requestId, result));
            if (wakeDescriptor >= 0)
                ops.Wake(wakeDescriptor);
        }
    }

    /// <summary>
    ///     Drains off-shard origin-TLS dial completions on the shard thread. Late completions release traffic keys
    ///     and close the descriptor instead of attaching to a gone stream.
    /// </summary>
    internal void ProcessOriginTlsCompletions()
    {
        lock (gate)
        {
            ProcessOriginTlsCompletionsCore();
        }
    }

    private void ProcessOriginTlsCompletionsCore()
    {
        while (originTlsCompletions.TryDequeue(out var completion))
        {
            if (disposed || !slots.Contains(completion.Slot) || completion.Slot.Loop is null)
            {
                completion.Result.DisposeLate(descriptor => ops.Close(descriptor));
                continue;
            }

            var loop = completion.Slot.Loop;
            loop.OnOriginTlsDialCompleted(completion.RequestId, completion.Result);
            ApplyInterest(completion.Slot);
            if (loop.State == H2H1InlineLoopState.Failed)
                RemoveSlot(completion.Slot);
        }

        ApplyPendingHandoffs();
    }

    private void DispatchCore(int descriptor, bool read, bool write)
    {
        if (disposed)
            return;

        if (wakeDescriptor >= 0 && descriptor == wakeDescriptor)
        {
            ops.DrainWake(wakeDescriptor);
            ProcessOriginTlsCompletionsCore();
            ApplyPendingHandoffs();
            return;
        }

        if (!byDescriptor.TryGetValue(descriptor, out var slot))
        {
            ops.Remove(descriptor);
            return;
        }

        var loop = slot.Loop;
        if (loop is null)
            return;

        try
        {
            if (descriptor == slot.Client)
            {
                if (read)
                    loop.OnDownstreamReadable();
                if (write && loop.State != H2H1InlineLoopState.Failed)
                    loop.OnDownstreamWritable();
            }
            else if (slot.Origins.Contains(descriptor))
            {
                if (read)
                    loop.OnOriginReadable();
                if (write && loop.State != H2H1InlineLoopState.Failed)
                    loop.OnOriginWritable();
            }
            else if (slot.Dials.Contains(descriptor) && write)
            {
                loop.OnOriginWritable();
            }

            TrackDial(slot);
            ApplyInterest(slot);
            if (loop.State == H2H1InlineLoopState.Failed)
                RemoveSlot(slot);
        }
        catch (Exception)
        {
            RemoveSlot(slot);
        }

        ApplyPendingHandoffs();
    }

    /// <summary>
    ///     Timeout for the shard's next <c>epoll_wait</c>: -1 when the shard has no active connections and no pending
    ///     deadlines, otherwise the nearest armed deadline capped at <paramref name="pollCeilingMilliseconds" />.
    /// </summary>
    internal int WaitTimeoutMilliseconds(long now, int pollCeilingMilliseconds)
    {
        lock (gate)
        {
            if (slots.Count == 0 && sweep.Count == 0)
                return -1;

            var timeout = sweep.NextTimeoutMilliseconds(now, tunnelDrainsPending: false);
            return timeout < 0 || timeout > pollCeilingMilliseconds ? pollCeilingMilliseconds : timeout;
        }
    }

    /// <summary>
    ///     Reactor timeout tick: expires loops whose origin-dial connect deadline passed. Returns the number of
    ///     expired dials.
    /// </summary>
    internal int SweepDeadlines(long now)
    {
        lock (gate)
        {
            return SweepDeadlinesCore(now);
        }
    }

    private int SweepDeadlinesCore(long now)
    {
        var expired = 0;
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            if (i >= slots.Count)
                continue;

            var slot = slots[i];
            var loop = slot.Loop;
            if (loop is null)
                continue;

            if (loop.CheckOriginDialDeadline(now))
            {
                expired++;
                TrackDial(slot);
                ApplyInterest(slot);
                if (loop.State == H2H1InlineLoopState.Failed)
                    RemoveSlot(slot);
            }
            else
            {
                TrackDial(slot);
            }
        }

        sweep.Sweep(now);
        ApplyPendingHandoffs();
        return expired;
    }

    private void ApplyPendingHandoffs()
    {
        if (!originHandoffPending)
            return;

        originHandoffPending = false;
        if (disposed)
            return;

        for (var i = 0; i < slots.Count; i++)
            ApplyInterest(slots[i]);
    }

    /// <summary>Applies the loop's current interest bits to the client and origin epoll registrations.</summary>
    internal void ApplyInterestForTests(int clientDescriptor)
    {
        lock (gate)
        {
            ApplyInterest(byDescriptor[clientDescriptor]);
        }
    }

    private void ApplyInterest(Slot slot)
    {
        var loop = slot.Loop;
        if (disposed || loop is null)
            return;

        var bits = loop.Interest;
        ops.Modify(slot.Client, ToEvents(bits, H2H1InlineInterest.DownstreamRead, H2H1InlineInterest.DownstreamWrite));

        loop.CollectOriginInterests(originInterestScratch);
        for (var i = 0; i < originInterestScratch.Count; i++)
        {
            var interest = originInterestScratch[i];
            var descriptor = interest.Descriptor;
            slot.Dials.Remove(descriptor);
            if (!slot.Origins.Contains(descriptor))
            {
                DetachStaleDescriptorOwner(descriptor);
                slot.Origins.Add(descriptor);
            }

            byDescriptor[descriptor] = slot;

            uint events = 0;
            if (interest.Read)
                events |= LinuxEpollNative.EpollIn;
            if (interest.Write)
                events |= LinuxEpollNative.EpollOut;

            if (slot.Registered.Contains(descriptor))
            {
                ops.Modify(descriptor, events);
            }
            else if (ops.Register(descriptor, events))
            {
                slot.Registered.Add(descriptor);
            }
        }

        loop.CollectDialDescriptors(dialScratch);
        for (var i = 0; i < dialScratch.Count; i++)
        {
            var descriptor = dialScratch[i];
            if (slot.Origins.Contains(descriptor))
                continue;
            if (!slot.Dials.Contains(descriptor)
                && byDescriptor.TryGetValue(descriptor, out var mapped)
                && !ReferenceEquals(mapped, slot))
            {
                DetachStaleDescriptorOwner(descriptor);
            }

            slot.Dials.Add(descriptor);
            byDescriptor[descriptor] = slot;
        }

        RemoveStaleDescriptors(slot, originInterestScratch, dialScratch);
    }

    private void RemoveStaleDescriptors(
        Slot slot,
        List<H2H1InlineOriginInterest> origins,
        List<int> dials)
    {
        staleScratch.Clear();
        foreach (var descriptor in slot.Origins)
        {
            if (!ContainsOrigin(origins, descriptor))
                staleScratch.Add(descriptor);
        }

        for (var i = 0; i < staleScratch.Count; i++)
            UntrackDescriptor(slot, staleScratch[i]);

        staleScratch.Clear();
        foreach (var descriptor in slot.Dials)
        {
            if (!dials.Contains(descriptor))
                staleScratch.Add(descriptor);
        }

        for (var i = 0; i < staleScratch.Count; i++)
            UntrackDescriptor(slot, staleScratch[i]);
    }

    private static bool ContainsOrigin(List<H2H1InlineOriginInterest> origins, int descriptor)
    {
        for (var i = 0; i < origins.Count; i++)
        {
            if (origins[i].Descriptor == descriptor)
                return true;
        }

        return false;
    }

    private void UntrackDescriptor(Slot slot, int descriptor)
    {
        slot.Origins.Remove(descriptor);
        slot.Dials.Remove(descriptor);
        if (byDescriptor.TryGetValue(descriptor, out var mapped))
        {
            if (!ReferenceEquals(mapped, slot))
            {
                slot.Registered.Remove(descriptor);
                return;
            }

            byDescriptor.Remove(descriptor);
        }

        if (slot.Registered.Remove(descriptor))
            ops.Remove(descriptor);
    }

    private void TrackDialCreated(Slot slot, int descriptor)
    {
        DetachStaleDescriptorOwner(descriptor);
        slot.Dials.Add(descriptor);
        byDescriptor[descriptor] = slot;
    }

    private void TrackDialArmed(Slot slot, int descriptor)
    {
        if (!byDescriptor.TryGetValue(descriptor, out var mapped) || !ReferenceEquals(mapped, slot))
            TrackDialCreated(slot, descriptor);
        else
            slot.Dials.Add(descriptor);

        slot.Registered.Add(descriptor);
    }

    private void DetachStaleDescriptorOwner(int descriptor)
    {
        if (!byDescriptor.TryGetValue(descriptor, out var previous))
            return;

        previous.Origins.Remove(descriptor);
        previous.Dials.Remove(descriptor);
        previous.Registered.Remove(descriptor);
        byDescriptor.Remove(descriptor);
    }

    private static uint ToEvents(H2H1InlineInterest bits, H2H1InlineInterest readBit, H2H1InlineInterest writeBit)
    {
        uint events = 0;
        if ((bits & readBit) != 0)
            events |= LinuxEpollNative.EpollIn;
        if ((bits & writeBit) != 0)
            events |= LinuxEpollNative.EpollOut;
        return events;
    }

    private void TrackDial(Slot slot)
    {
        var loop = slot.Loop;
        var current = loop?.OriginDial;
        if (ReferenceEquals(current, slot.TrackedDial))
            return;

        if (slot.TrackedDial is not null)
            sweep.Untrack(slot.TrackedDial);
        slot.TrackedDial = current;
        if (current is not null && current.HasPendingDeadline)
            sweep.Track(current);
    }

    private void RemoveSlot(Slot slot, bool notify = true)
    {
        var removed = slots.Remove(slot);
        UntrackDescriptor(slot, slot.Client);
        RemoveMapping(slot, slot.Client);
        staleScratch.Clear();
        foreach (var descriptor in slot.Origins)
            staleScratch.Add(descriptor);
        foreach (var descriptor in slot.Dials)
            staleScratch.Add(descriptor);
        for (var i = 0; i < staleScratch.Count; i++)
            UntrackDescriptor(slot, staleScratch[i]);
        if (slot.TrackedDial is not null)
        {
            sweep.Untrack(slot.TrackedDial);
            slot.TrackedDial = null;
        }

        var loop = slot.Loop;
        slot.Loop = null;
        loop?.Dispose();
        if (notify && removed)
            onConnectionClosed?.Invoke();
    }

    private void RemoveMapping(Slot slot, int descriptor)
    {
        if (descriptor < 0)
            return;

        if (byDescriptor.TryGetValue(descriptor, out var mapped) && ReferenceEquals(mapped, slot))
            byDescriptor.Remove(descriptor);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            while (originTlsCompletions.TryDequeue(out var late))
                late.Result.DisposeLate(descriptor => ops.Close(descriptor));
            for (var i = slots.Count - 1; i >= 0; i--)
                RemoveSlot(slots[i]);
            byDescriptor.Clear();
            originPool.Dispose();
        }
    }
}
