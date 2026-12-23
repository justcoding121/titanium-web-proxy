using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Lock-free fixed-ring table keyed by the full HTTP/2 stream id.
///     <para>
///         The table is a fixed ring of <see cref="RingSize" /> slots indexed by
///         <c>(streamId >> 1) & (RingSize - 1)</c>. Each slot holds an immutable
///         <see cref="Entry" /> carrying the <em>full</em> stream id plus the value, so a slot is only
///         a match when the stored id equals the looked-up id. The ring arrays are never resized, so
///         the old resize race (a clear landing on a stale array) is structurally gone.
///     </para>
///     <para>
///         The common path is lock-free: add claims an empty slot with a single
///         <see cref="Interlocked.CompareExchange{T}(ref T, T, T)" /> on the slot reference (which
///         atomically publishes both the id and the value), read is a <see cref="Volatile.Read{T}(ref T)" />
///         plus a full-id compare, and remove clears the slot with a compare-exchange that only
///         succeeds while the slot still holds the exact entry being removed. A stream whose ring slot
///         is occupied by a <em>different</em> live stream falls through to a small locked overflow
///         table, which is only consulted when its count is non-zero.
///     </para>
///     <para>
///         Each stream id is added at most once per connection: the caller never adds the same id
///         twice and never uses an id before its add returns, so a slot or overflow entry is never
///         overwritten or observed before publication.
///     </para>
/// </summary>
internal sealed class StreamSlotTable<T> where T : class
{
    private const int RingSize = 256;
    private const int RingMask = RingSize - 1;

    /// <summary>Immutable slot payload: the full stream id and its value, published as one reference.</summary>
    private sealed class Entry
    {
        internal readonly int Id;
        internal readonly T Value;

        internal Entry(int id, T value)
        {
            Id = id;
            Value = value;
        }
    }

    private readonly Entry?[] slots = new Entry?[RingSize];
    private readonly Dictionary<int, T> overflow = new();
    private readonly object overflowGate = new();
    private int overflowCount;
    private int count;

    internal int Count => Volatile.Read(ref count);

    private static int SlotIndex(int streamId) => (streamId >> 1) & RingMask;

    internal bool TryAdd(int streamId, T value)
    {
        var idx = SlotIndex(streamId);
        var entry = new Entry(streamId, value);
        while (true)
        {
            var existing = Volatile.Read(ref slots[idx]);
            if (existing is null)
            {
                // If the overflow table is non-empty, make sure this id is not already parked
                // there (e.g. it was added while the ring slot was occupied, then the ring slot
                // freed). The common path (overflowCount == 0) stays lock-free.
                if (Volatile.Read(ref overflowCount) > 0)
                {
                    lock (overflowGate)
                    {
                        if (overflow.ContainsKey(streamId))
                            return false;
                    }
                }

                if (Interlocked.CompareExchange(ref slots[idx], entry, null) is null)
                {
                    Interlocked.Increment(ref count);
                    return true;
                }

                continue; // lost the claim race; re-read the slot
            }

            if (existing.Id == streamId)
                return false; // duplicate

            // Slot occupied by a different live stream -> overflow.
            break;
        }

        lock (overflowGate)
        {
            if (overflow.ContainsKey(streamId))
                return false;

            // Publish the non-zero overflow count before the dictionary write so a reader that
            // observes overflowCount > 0 is guaranteed to see the entry once it takes the lock.
            Interlocked.Increment(ref overflowCount);
            overflow[streamId] = value;
            Interlocked.Increment(ref count);
            return true;
        }
    }

    internal bool TryGet(int streamId, [NotNullWhen(true)] out T? value)
    {
        var idx = SlotIndex(streamId);
        var entry = Volatile.Read(ref slots[idx]);
        if (entry is not null && entry.Id == streamId)
        {
            value = entry.Value;
            return true;
        }

        if (Volatile.Read(ref overflowCount) > 0)
        {
            lock (overflowGate)
            {
                if (overflow.TryGetValue(streamId, out value))
                    return true;
            }
        }

        value = null;
        return false;
    }

    internal bool Contains(int streamId) => TryGet(streamId, out _);

    internal bool TryRemove(int streamId, out T? value)
    {
        var idx = SlotIndex(streamId);
        var entry = Volatile.Read(ref slots[idx]);
        if (entry is not null && entry.Id == streamId)
        {
            // Only clear the slot if it still holds the exact entry being removed, so a finished
            // stream is never resurrected and a live stream is never clobbered.
            if (Interlocked.CompareExchange(ref slots[idx], null, entry) == entry)
            {
                value = entry.Value;
                Interlocked.Decrement(ref count);
                return true;
            }
        }

        if (Volatile.Read(ref overflowCount) > 0)
        {
            lock (overflowGate)
            {
                if (overflow.Remove(streamId, out value))
                {
                    Interlocked.Decrement(ref overflowCount);
                    Interlocked.Decrement(ref count);
                    return true;
                }
            }
        }

        value = null;
        return false;
    }

    /// <summary>Returns a snapshot of the live values; safe to iterate outside the table.</summary>
    internal T[] SnapshotValues()
    {
        var result = new List<T>(Math.Max(0, Count));
        for (var i = 0; i < RingSize; i++)
        {
            var entry = Volatile.Read(ref slots[i]);
            if (entry is not null)
                result.Add(entry.Value);
        }

        if (Volatile.Read(ref overflowCount) > 0)
        {
            lock (overflowGate)
            {
                foreach (var v in overflow.Values)
                    result.Add(v);
            }
        }

        return result.ToArray();
    }

    /// <summary>Returns a snapshot of the live (stream id, value) pairs; safe to iterate outside the table.</summary>
    internal List<(int StreamId, T Value)> SnapshotEntries()
    {
        var result = new List<(int, T)>(Math.Max(0, Count));
        for (var i = 0; i < RingSize; i++)
        {
            var entry = Volatile.Read(ref slots[i]);
            if (entry is not null)
                result.Add((entry.Id, entry.Value));
        }

        if (Volatile.Read(ref overflowCount) > 0)
        {
            lock (overflowGate)
            {
                foreach (var kv in overflow)
                    result.Add((kv.Key, kv.Value));
            }
        }

        return result;
    }

    /// <summary>Removes and returns every live value, leaving the table empty.</summary>
    internal List<T> DrainAll()
    {
        var result = new List<T>(Math.Max(0, Count));
        var removed = 0;
        for (var i = 0; i < RingSize; i++)
        {
            var entry = Interlocked.Exchange(ref slots[i], null);
            if (entry is not null)
            {
                result.Add(entry.Value);
                removed++;
            }
        }

        lock (overflowGate)
        {
            if (overflow.Count > 0)
            {
                foreach (var v in overflow.Values)
                {
                    result.Add(v);
                    removed++;
                }
                overflow.Clear();
                Volatile.Write(ref overflowCount, 0);
            }
        }

        // Subtract exactly what this drain removed. A concurrent TryRemove that cleared its slot
        // just before the drain decrements after this point, so writing 0 here would leave the
        // counter negative and break the next List<T>(Count) allocation.
        Interlocked.Add(ref count, -removed);
        return result;
    }
}
