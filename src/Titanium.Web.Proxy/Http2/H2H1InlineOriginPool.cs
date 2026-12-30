using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Destination key for the shard-local idle h1c origin pool. The inline origin leg dials one fixed IPv4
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

/// <summary>
///     Shard-local pool of idle keep-alive h1c origin descriptors keyed by <c>(host, port)</c>. One owning shard
///     thread is the only caller: there are no locks and no background work. The pool is bounded by a small
///     per-shard cap; returning a descriptor when the pool is already at cap fails so the caller closes that fd
///     instead of pooling it. A completed stream returns its origin here, and a later stream to the same origin
///     takes an idle descriptor instead of dialing. Concurrent streams never share a live descriptor because a
///     descriptor is only returned after its stream completed.
/// </summary>
internal sealed class H2H1InlineOriginPool : IDisposable
{
    /// <summary>Default per-shard cap on idle origin descriptors.</summary>
    internal const int DefaultCapacity = 8;

    private sealed class TlsEntry
    {
        internal TlsEntry(int descriptor, IH2H1InlineOriginLeg leg)
        {
            Descriptor = descriptor;
            Leg = leg;
        }

        internal int Descriptor { get; }

        internal IH2H1InlineOriginLeg Leg { get; }
    }

    private readonly int capacity;
    private readonly Action<int>? closeDescriptor;
    private readonly Dictionary<H2H1InlineOriginKey, List<int>> idle = new();
    private readonly Dictionary<H2H1InlineOriginKey, List<TlsEntry>> idleTls = new();
    private int count;
    private bool disposed;

    internal H2H1InlineOriginPool(int capacity = DefaultCapacity, Action<int>? closeDescriptor = null)
    {
        this.capacity = capacity < 0 ? 0 : capacity;
        this.closeDescriptor = closeDescriptor;
    }

    /// <summary>Number of idle origin descriptors currently held by the pool.</summary>
    internal int Count => count;

    /// <summary>Per-shard cap on idle origin descriptors.</summary>
    internal int Capacity => capacity;

    /// <summary>
    ///     Invoked when a descriptor is stored in the pool so the owning shard can drop its previous descriptor
    ///     mapping before another loop takes the descriptor.
    /// </summary>
    internal Action<int>? DescriptorReturned { get; set; }

    /// <summary>
    ///     Takes an idle descriptor for <paramref name="key" />, if one is pooled. Returns false when the pool is
    ///     empty for that key or disposed; the caller then dials a fresh origin.
    /// </summary>
    internal bool TryTake(H2H1InlineOriginKey key, out int descriptor)
    {
        descriptor = -1;
        if (disposed || count <= 0)
            return false;

        if (!idle.TryGetValue(key, out var bucket) || bucket.Count == 0)
            return false;

        descriptor = bucket[bucket.Count - 1];
        bucket.RemoveAt(bucket.Count - 1);
        count--;
        if (bucket.Count == 0)
            idle.Remove(key);
        return true;
    }

    /// <summary>
    ///     Returns a completed keep-alive descriptor to the pool. Returns false when the pool is disposed, the
    ///     descriptor is invalid, or the pool is already at cap; the caller closes the descriptor on false.
    /// </summary>
    internal bool TryReturn(H2H1InlineOriginKey key, int descriptor)
    {
        if (disposed || descriptor < 0 || count >= capacity)
            return false;

        if (!idle.TryGetValue(key, out var bucket))
        {
            bucket = new List<int>(4);
            idle.Add(key, bucket);
        }

        bucket.Add(descriptor);
        count++;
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
        if (disposed || count <= 0)
            return false;

        if (!idleTls.TryGetValue(key, out var bucket) || bucket.Count == 0)
            return false;

        var entry = bucket[bucket.Count - 1];
        bucket.RemoveAt(bucket.Count - 1);
        count--;
        if (bucket.Count == 0)
            idleTls.Remove(key);
        descriptor = entry.Descriptor;
        leg = entry.Leg;
        return true;
    }

    /// <summary>
    ///     Returns a completed keep-alive TLS origin leg to the pool, parking its rented buffers. Returns false when
    ///     the pool is disposed, the leg cannot be pooled, or the pool is already at cap; the caller closes the leg on
    ///     false.
    /// </summary>
    internal bool TryReturnTls(H2H1InlineOriginKey key, int descriptor, IH2H1InlineOriginLeg leg)
    {
        if (disposed || descriptor < 0 || leg is null || count >= capacity)
            return false;

        if (leg is IH2H1InlineOriginLegPooling pooling)
        {
            if (!pooling.CanPool())
                return false;
            pooling.ParkForPool();
        }

        if (!idleTls.TryGetValue(key, out var bucket))
        {
            bucket = new List<TlsEntry>(4);
            idleTls.Add(key, bucket);
        }

        bucket.Add(new TlsEntry(descriptor, leg));
        count++;
        DescriptorReturned?.Invoke(descriptor);
        return true;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        foreach (var bucket in idle.Values)
        {
            for (var i = 0; i < bucket.Count; i++)
                closeDescriptor?.Invoke(bucket[i]);
        }

        foreach (var bucket in idleTls.Values)
        {
            for (var i = 0; i < bucket.Count; i++)
                bucket[i].Leg.Close();
        }

        idle.Clear();
        idleTls.Clear();
        count = 0;
    }
}
