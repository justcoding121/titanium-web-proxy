using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Destination key for the shard-local h1c origin pool. The inline origin leg dials one fixed IPv4
///     <c>sockaddr_in</c> target, so the key is the destination host address plus port parsed from that address.
/// </summary>
internal readonly struct H2H1InlineOriginKey : IEquatable<H2H1InlineOriginKey>
{
    private readonly uint host;
    private readonly int port;

    internal H2H1InlineOriginKey(uint host, int port)
    {
        this.host = host;
        this.port = port;
    }

    /// <summary>Reads the host address and big-endian port from a Linux IPv4 <c>sockaddr_in</c>.</summary>
    internal static H2H1InlineOriginKey FromSockAddrIn(ReadOnlySpan<byte> address)
    {
        if (address.Length < 8)
            return default;

        var host = ((uint)address[4] << 24)
            | ((uint)address[5] << 16)
            | ((uint)address[6] << 8)
            | address[7];
        var port = (address[2] << 8) | address[3];
        return new H2H1InlineOriginKey(host, port);
    }

    public bool Equals(H2H1InlineOriginKey other) => host == other.host && port == other.port;

    public override bool Equals(object? obj) => obj is H2H1InlineOriginKey other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(host, port);
}

internal enum H2H1InlineOriginAcquireStatus
{
    Rented = 0,
    Dial = 1,
    Wait = 2,
    Disposed = 3
}

internal sealed class H2H1InlineOriginWaiter
{
    internal H2H1InlineOriginWaiter(
        H2H1InlineOriginKey key,
        bool tls,
        Action<int, IH2H1InlineOriginLeg?> onReady)
    {
        Key = key;
        Tls = tls;
        OnReady = onReady;
    }

    internal H2H1InlineOriginKey Key { get; }

    internal bool Tls { get; }

    internal Action<int, IH2H1InlineOriginLeg?> OnReady { get; }

    internal LinkedListNode<H2H1InlineOriginWaiter>? Node;

    internal bool Active;
}

/// <summary>
///     Per-(shard, origin) bounded pool of idle and in-flight h1c origin descriptors. One owning shard thread is
///     the only caller: there are no locks and no background work. Each destination keeps a FIFO idle queue bounded
///     by <see cref="IdleCap" />, bounds checked-out and dialing streams by <see cref="MaxPerShard" />, and bounds
///     all live descriptors (idle plus in-flight) by <see cref="OriginCeiling" />. A stream that finds every limit
///     reached waits in a FIFO queue; a returning descriptor is handed directly to the oldest matching waiter, and
///     a closed descriptor frees a FIFO dial turn when capacity drops. Concurrent streams never share a live
///     descriptor because a descriptor is only returned after its stream completed.
/// </summary>
internal sealed class H2H1InlineOriginPool : IDisposable
{
    /// <summary>Default per-shard idle cap on origin descriptors.</summary>
    internal const int DefaultCapacity = 128;

    /// <summary>Default idle cap per (shard, origin).</summary>
    internal const int DefaultIdleCap = 128;

    /// <summary>Default in-flight cap per (shard, origin).</summary>
    internal const int DefaultMaxPerShard = 128;

    /// <summary>Default ceiling on live (idle plus in-flight) descriptors per (shard, origin).</summary>
    internal const int DefaultOriginCeiling = 256;

    private sealed class Entry
    {
        internal Entry(int descriptor, IH2H1InlineOriginLeg? leg, bool liveCounted)
        {
            Descriptor = descriptor;
            Leg = leg;
            LiveCounted = liveCounted;
        }

        internal int Descriptor { get; }

        internal IH2H1InlineOriginLeg? Leg { get; }

        internal bool LiveCounted { get; }
    }

    private sealed class KeyState
    {
        internal readonly Queue<Entry> IdlePlain = new();
        internal readonly Queue<Entry> IdleTls = new();
        internal readonly LinkedList<H2H1InlineOriginWaiter> Waiters = new();
        internal int Live;
    }

    private readonly int capacity;
    private readonly int maxPerShard;
    private readonly int originCeiling;
    private readonly Action<int>? closeDescriptor;
    private readonly Dictionary<H2H1InlineOriginKey, KeyState> states = new();
    private bool disposed;

    internal H2H1InlineOriginPool(
        int capacity = DefaultCapacity,
        Action<int>? closeDescriptor = null,
        int maxPerShard = DefaultMaxPerShard,
        int originCeiling = DefaultOriginCeiling)
    {
        this.capacity = capacity < 0 ? 0 : capacity;
        this.maxPerShard = maxPerShard < 0 ? 0 : maxPerShard;
        this.originCeiling = originCeiling < 0 ? 0 : originCeiling;
        this.closeDescriptor = closeDescriptor;
    }

    /// <summary>Number of idle origin descriptors currently held by the pool.</summary>
    internal int Count
    {
        get
        {
            var count = 0;
            foreach (var state in states.Values)
                count += state.IdlePlain.Count + state.IdleTls.Count;
            return count;
        }
    }

    /// <summary>Per-(shard, origin) cap on idle origin descriptors.</summary>
    internal int Capacity => capacity;

    /// <summary>Per-(shard, origin) idle cap.</summary>
    internal int IdleCap => capacity;

    /// <summary>Per-(shard, origin) cap on in-flight (checked-out or dialing) origin descriptors.</summary>
    internal int MaxPerShard => maxPerShard;

    /// <summary>Per-(shard, origin) ceiling on all live descriptors, idle plus in-flight.</summary>
    internal int OriginCeiling => originCeiling;

    /// <summary>Number of live descriptors across every destination in this pool (tests and diagnostics).</summary>
    internal int LiveCount
    {
        get
        {
            var count = 0;
            foreach (var state in states.Values)
                count += state.Live;
            return count;
        }
    }

    /// <summary>Number of streams queued for an origin descriptor or dial turn.</summary>
    internal int WaiterCount
    {
        get
        {
            var count = 0;
            foreach (var state in states.Values)
                count += state.Waiters.Count;
            return count;
        }
    }

    /// <summary>
    ///     Invoked when a descriptor is stored in or handed out of the pool so the owning shard can drop its
    ///     previous descriptor mapping before another loop takes the descriptor.
    /// </summary>
    internal Action<int>? DescriptorReturned { get; set; }

    /// <summary>Invoked after a returning descriptor or freed slot wakes a queued waiter.</summary>
    internal Action? HandoffMade { get; set; }

    internal H2H1InlineOriginAcquireStatus TryAcquire(
        H2H1InlineOriginKey key,
        bool tls,
        H2H1InlineOriginWaiter? waiter,
        out int descriptor,
        out IH2H1InlineOriginLeg? leg)
    {
        descriptor = -1;
        leg = null;
        if (disposed)
            return H2H1InlineOriginAcquireStatus.Disposed;

        var state = GetOrCreateState(key);
        var idle = tls ? state.IdleTls : state.IdlePlain;
        if (idle.Count > 0)
        {
            var entry = idle.Dequeue();
            descriptor = entry.Descriptor;
            leg = entry.Leg;
            return H2H1InlineOriginAcquireStatus.Rented;
        }

        if (CanReserve(state))
        {
            state.Live++;
            return H2H1InlineOriginAcquireStatus.Dial;
        }

        if (waiter is null)
            return H2H1InlineOriginAcquireStatus.Wait;

        waiter.Node = state.Waiters.AddLast(waiter);
        waiter.Active = true;
        return H2H1InlineOriginAcquireStatus.Wait;
    }

    /// <summary>
    ///     Returns a completed keep-alive origin descriptor. A matching queued waiter takes it directly in FIFO
    ///     order; otherwise it is parked on the idle queue up to the idle cap. Returns false when the caller must
    ///     close the descriptor; the pool has already released that connection's live count in that case.
    /// </summary>
    internal bool Return(
        H2H1InlineOriginKey key,
        int descriptor,
        IH2H1InlineOriginLeg? leg,
        bool tls)
    {
        if (disposed || descriptor < 0 || (tls && leg is null))
            return false;

        var state = FindState(key);
        if (state is null)
            return false;

        if (tls && leg is IH2H1InlineOriginLegPooling pooling)
        {
            if (!pooling.CanPool())
            {
                ReleaseLiveCore(key, state);
                return false;
            }

            pooling.ParkForPool();
        }

        var node = state.Waiters.First;
        while (node is not null)
        {
            var waiter = node.Value;
            if (waiter.Active && waiter.Tls == tls)
            {
                state.Waiters.Remove(node);
                waiter.Node = null;
                waiter.Active = false;
                DescriptorReturned?.Invoke(descriptor);
                waiter.OnReady(descriptor, tls ? leg : null);
                HandoffMade?.Invoke();
                return true;
            }

            node = node.Next;
        }

        var idle = tls ? state.IdleTls : state.IdlePlain;
        if (idle.Count < capacity)
        {
            idle.Enqueue(new Entry(descriptor, tls ? leg : null, liveCounted: true));
            DescriptorReturned?.Invoke(descriptor);
            return true;
        }

        ReleaseLiveCore(key, state);
        return false;
    }

    /// <summary>Releases one live reservation or checked-out connection that closed instead of returning.</summary>
    internal void ReleaseLive(H2H1InlineOriginKey key)
    {
        var state = FindState(key);
        if (state is null)
            return;

        ReleaseLiveCore(key, state);
    }

    /// <summary>Removes a queued waiter when its stream ends before it receives a descriptor.</summary>
    internal void CancelWaiter(H2H1InlineOriginWaiter? waiter)
    {
        if (waiter is null || !waiter.Active)
            return;

        waiter.Active = false;
        var node = waiter.Node;
        waiter.Node = null;
        if (node?.List is { } list)
            list.Remove(node);

        if (states.TryGetValue(waiter.Key, out var state))
            CleanupState(waiter.Key, state);
    }

    /// <summary>
    ///     Takes an idle descriptor for <paramref name="key" />, if one is pooled. Kept for the existing
    ///     loop-level callers that do not reserve runtime slots.
    /// </summary>
    internal bool TryTake(H2H1InlineOriginKey key, out int descriptor)
    {
        descriptor = -1;
        if (disposed)
            return false;

        var state = FindState(key);
        if (state is null || state.IdlePlain.Count == 0)
            return false;

        var entry = state.IdlePlain.Dequeue();
        descriptor = entry.Descriptor;
        return true;
    }

    /// <summary>
    ///     Returns a completed keep-alive descriptor to the idle queue. Returns false when the pool is disposed,
    ///     the descriptor is invalid, or the idle cap is already reached.
    /// </summary>
    internal bool TryReturn(H2H1InlineOriginKey key, int descriptor)
    {
        if (disposed || descriptor < 0)
            return false;

        var state = GetOrCreateState(key);
        if (state.IdlePlain.Count >= capacity || !TryReserveLegacy(state))
        {
            CleanupState(key, state);
            return false;
        }

        state.IdlePlain.Enqueue(new Entry(descriptor, null, liveCounted: true));
        DescriptorReturned?.Invoke(descriptor);
        return true;
    }

    /// <summary>
    ///     Takes an idle TLS origin leg for <paramref name="key" />, if one is pooled. The leg keeps its descriptor
    ///     and traffic keys; it re-rents its working buffers lazily on the next operation.
    /// </summary>
    internal bool TryTakeTls(H2H1InlineOriginKey key, out int descriptor, out IH2H1InlineOriginLeg? leg)
    {
        descriptor = -1;
        leg = null;
        if (disposed)
            return false;

        var state = FindState(key);
        if (state is null || state.IdleTls.Count == 0)
            return false;

        var entry = state.IdleTls.Dequeue();
        descriptor = entry.Descriptor;
        leg = entry.Leg;
        return true;
    }

    /// <summary>
    ///     Returns a completed keep-alive TLS origin leg to the pool, parking its rented buffers. Returns false when
    ///     the pool is disposed, the leg cannot be pooled, or the idle cap is already reached.
    /// </summary>
    internal bool TryReturnTls(H2H1InlineOriginKey key, int descriptor, IH2H1InlineOriginLeg leg)
    {
        if (disposed || descriptor < 0 || leg is null)
            return false;

        var state = GetOrCreateState(key);
        if (state.IdleTls.Count >= capacity)
        {
            CleanupState(key, state);
            return false;
        }

        if (leg is IH2H1InlineOriginLegPooling pooling)
        {
            if (!pooling.CanPool())
            {
                CleanupState(key, state);
                return false;
            }

            pooling.ParkForPool();
        }

        if (!TryReserveLegacy(state))
        {
            CleanupState(key, state);
            return false;
        }

        state.IdleTls.Enqueue(new Entry(descriptor, leg, liveCounted: true));
        DescriptorReturned?.Invoke(descriptor);
        return true;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        foreach (var pair in states)
        {
            var state = pair.Value;
            while (state.IdlePlain.Count > 0)
            {
                var entry = state.IdlePlain.Dequeue();
                if (entry.LiveCounted && state.Live > 0)
                    state.Live--;
                closeDescriptor?.Invoke(entry.Descriptor);
            }

            while (state.IdleTls.Count > 0)
            {
                var entry = state.IdleTls.Dequeue();
                if (entry.LiveCounted && state.Live > 0)
                    state.Live--;
                entry.Leg?.Close();
            }

            var node = state.Waiters.First;
            while (node is not null)
            {
                node.Value.Active = false;
                node.Value.Node = null;
                node = node.Next;
            }

            state.Waiters.Clear();
            state.Live = 0;
        }

        states.Clear();
    }

    private void ReleaseLiveCore(H2H1InlineOriginKey key, KeyState state)
    {
        if (state.Live == 0)
            return;

        state.Live--;
        ServeWaiters(key, state);
        CleanupState(key, state);
    }

    private void ServeWaiters(H2H1InlineOriginKey key, KeyState state)
    {
        while (state.Waiters.Count > 0 && CanReserve(state))
        {
            var node = state.Waiters.First!;
            var waiter = node.Value;
            state.Waiters.RemoveFirst();
            waiter.Node = null;
            waiter.Active = false;
            state.Live++;
            waiter.OnReady(-1, null);
            HandoffMade?.Invoke();
        }
    }

    private bool CanReserve(KeyState state)
    {
        var idle = state.IdlePlain.Count + state.IdleTls.Count;
        var inFlight = state.Live - idle;
        return state.Live < originCeiling && inFlight < maxPerShard;
    }

    private bool TryReserveLegacy(KeyState state)
    {
        if (!CanReserve(state))
            return false;

        state.Live++;
        return true;
    }

    private KeyState GetOrCreateState(H2H1InlineOriginKey key)
    {
        if (!states.TryGetValue(key, out var state))
        {
            state = new KeyState();
            states.Add(key, state);
        }

        return state;
    }

    private KeyState? FindState(H2H1InlineOriginKey key) =>
        states.TryGetValue(key, out var state) ? state : null;

    private void CleanupState(H2H1InlineOriginKey key, KeyState state)
    {
        if (state.Live == 0
            && state.Waiters.Count == 0
            && state.IdlePlain.Count == 0
            && state.IdleTls.Count == 0)
        {
            states.Remove(key);
        }
    }
}
