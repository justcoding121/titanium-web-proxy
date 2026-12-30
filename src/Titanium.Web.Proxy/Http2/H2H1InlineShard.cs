using System;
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

        internal int Origin = -1;

        internal int Dial = -1;

        internal H2H1InlineLoop? Loop;

        internal H2H1InlineOriginDial? TrackedDial;
    }

    private readonly IH2H1InlineShardOps ops;
    private readonly byte[] originAddress;
    private readonly Func<int, H1InlineTlsHandoff, IH2H1InlineDownstreamLeg>? downstreamLegFactory;
    private readonly Func<int, IH2H1InlineOriginLeg>? originLegFactory;
    private readonly IH2H1InlineOriginDialOps? dialOpsOverride;
    private readonly int connectTimeoutMilliseconds;
    private readonly int maxConnections;
    private readonly Func<long> nowMilliseconds;
    private readonly H2H1InlineDialSweep sweep = new();
    private readonly H2H1InlineOriginPool originPool;
    private readonly List<Slot> slots = new();
    private readonly Dictionary<int, Slot> byDescriptor = new();
    private readonly Action? onConnectionClosed;
    private readonly object gate = new();
    private bool disposed;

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
        Action? onConnectionClosed = null)
    {
        this.ops = ops ?? throw new ArgumentNullException(nameof(ops));
        this.originAddress = originAddress ?? throw new ArgumentNullException(nameof(originAddress));
        this.downstreamLegFactory = downstreamLegFactory;
        this.originLegFactory = originLegFactory;
        dialOpsOverride = dialOps;
        this.connectTimeoutMilliseconds = connectTimeoutMilliseconds;
        this.maxConnections = maxConnections;
        this.nowMilliseconds = nowMilliseconds ?? ReadClock;
        this.onConnectionClosed = onConnectionClosed;
        originPool = new H2H1InlineOriginPool(originPoolCapacity, descriptor =>
        {
            byDescriptor.Remove(descriptor);
            this.ops.Close(descriptor);
        });
        originPool.DescriptorReturned = descriptor =>
        {
            if (byDescriptor.TryGetValue(descriptor, out var mapped) && mapped.Origin == descriptor)
                mapped.Origin = -1;
            byDescriptor.Remove(descriptor);
        };
    }

    private static long ReadClock() => Environment.TickCount64;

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
            return OfferTlsCore(clientDescriptor, handoff);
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

            var dialOps = dialOpsOverride ?? new H2H1InlineLinuxOriginDialOps(fd =>
            {
                slot.Dial = fd;
                byDescriptor[fd] = slot;
                return ops.Register(fd, LinuxEpollNative.EpollOut);
            });

            IH2H1InlineOriginLeg CreateOrigin(int descriptor)
            {
                slot.Dial = -1;
                slot.Origin = descriptor;
                byDescriptor[descriptor] = slot;
                return originLegFactory is not null
                    ? originLegFactory(descriptor)
                    : new H2H1InlineSocketOriginLeg(descriptor, ops);
            }

            loop = new H2H1InlineLoop(
                downstream,
                dialOps,
                originAddress,
                CreateOrigin,
                connectTimeoutMilliseconds,
                nowMilliseconds,
                originPool: originPool);
            slot.Loop = loop;
            slots.Add(slot);
            byDescriptor[clientDescriptor] = slot;

            if (!ops.Register(clientDescriptor, LinuxEpollNative.EpollIn))
            {
                RemoveSlot(slot, notify: false);
                return false;
            }

            ApplyInterest(slot);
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

    private void DispatchCore(int descriptor, bool read, bool write)
    {
        if (disposed || !byDescriptor.TryGetValue(descriptor, out var slot))
            return;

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
            else if (descriptor == slot.Origin)
            {
                if (read)
                    loop.OnOriginReadable();
                if (write && loop.State != H2H1InlineLoopState.Failed)
                    loop.OnOriginWritable();
            }
            else if (descriptor == slot.Dial && write)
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
    }

    /// <summary>
    ///     Timeout for the shard's next <c>epoll_wait</c>: the nearest armed origin-dial deadline, capped at the
    ///     1000 ms sweep ceiling, or -1 when no dial is pending.
    /// </summary>
    internal int NextTimeoutMilliseconds(long now)
    {
        lock (gate)
        {
            return sweep.NextTimeoutMilliseconds(now, tunnelDrainsPending: false);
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
        return expired;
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

        if (slot.Origin >= 0 && slot.Origin != slot.Dial)
        {
            ops.Modify(
                slot.Origin,
                ToEvents(bits, H2H1InlineInterest.OriginRead, H2H1InlineInterest.OriginWrite));
        }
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
        RemoveMapping(slot, slot.Client);
        if (slot.Origin >= 0)
            RemoveMapping(slot, slot.Origin);
        if (slot.Dial >= 0 && slot.Dial != slot.Origin)
            RemoveMapping(slot, slot.Dial);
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
            for (var i = slots.Count - 1; i >= 0; i--)
                RemoveSlot(slots[i]);
            byDescriptor.Clear();
            originPool.Dispose();
        }
    }
}
