using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Bounded, open-addressed hash table keyed by the full HTTP/2 stream id.
///     <para>
///         The table is sized by the number of <em>active</em> streams, never by the stream id, so a
///         long-lived connection that has served millions of sequential requests keeps a small table
///         instead of growing to the stream-id range. Every lookup compares the full stream id, so a
///         slot is only a match when the stored id equals the looked-up id; a new stream whose hash
///         collides with a long-lived stream probes to the next free slot and never overwrites it.
///     </para>
///     <para>
///         Concurrency: all mutations (insert, remove, resize) and reads are serialized by a private
///         lock. This is what rules out the resize race the previous direct-indexed array had: a
///         <c>ReadLoop</c> clear could land on the old array after <c>Array.Copy</c> and before the new
///         array was published, resurrecting a finished stream. Here a clear always targets the current
///         published array and a resize copies that same array under the same lock, so a clear can never
///         be lost and a resize can never miss one. The critical sections are tiny (a probe or a copy)
///         and allocate nothing per request, unlike a node-per-entry dictionary.
///     </para>
/// </summary>
internal sealed class StreamSlotTable<T> where T : class
{
    private const int InitialCapacity = 16;

    // Stream ids are odd and >= 1, so 0 is a safe "empty slot" sentinel.
    private int[] ids = new int[InitialCapacity];
    private T?[] values = new T?[InitialCapacity];
    private int count;
    private readonly object gate = new();

    internal int Count
    {
        get
        {
            lock (gate)
                return count;
        }
    }

    internal int Capacity
    {
        get
        {
            lock (gate)
                return ids.Length;
        }
    }

    private static int Hash(int streamId) => (int)((uint)streamId * 2654435761u) & 0x7fffffff;

    internal bool TryAdd(int streamId, T value)
    {
        lock (gate)
        {
            if ((count + 1) * 2 > ids.Length)
                Resize(ids.Length * 2);

            var mask = ids.Length - 1;
            var idx = Hash(streamId) & mask;
            while (true)
            {
                var existing = ids[idx];
                if (existing == 0)
                {
                    values[idx] = value;
                    ids[idx] = streamId;
                    count++;
                    return true;
                }

                if (existing == streamId)
                    return false;

                idx = (idx + 1) & mask;
            }
        }
    }

    internal bool TryGet(int streamId, [NotNullWhen(true)] out T? value)
    {
        lock (gate)
        {
            var mask = ids.Length - 1;
            var idx = Hash(streamId) & mask;
            while (true)
            {
                var existing = ids[idx];
                if (existing == 0)
                {
                    value = null;
                    return false;
                }

                if (existing == streamId)
                {
                    value = values[idx]!;
                    return true;
                }

                idx = (idx + 1) & mask;
            }
        }
    }

    internal bool Contains(int streamId) => TryGet(streamId, out _);

    internal bool TryRemove(int streamId, out T? value)
    {
        lock (gate)
        {
            var mask = ids.Length - 1;
            var idx = Hash(streamId) & mask;
            while (true)
            {
                var existing = ids[idx];
                if (existing == 0)
                {
                    value = null;
                    return false;
                }

                if (existing == streamId)
                {
                    value = values[idx];
                    DeleteAt(idx, mask);
                    count--;
                    if (ids.Length > InitialCapacity && count * 8 < ids.Length)
                        Resize(ids.Length / 2);
                    return true;
                }

                idx = (idx + 1) & mask;
            }
        }
    }

    /// <summary>Returns a snapshot of the live values; safe to iterate outside the lock.</summary>
    internal T[] SnapshotValues()
    {
        lock (gate)
        {
            var result = new T[count];
            var n = 0;
            for (var i = 0; i < ids.Length; i++)
            {
                if (ids[i] != 0)
                    result[n++] = values[i]!;
            }

            return result;
        }
    }

    /// <summary>Returns a snapshot of the live (stream id, value) pairs; safe to iterate outside the lock.</summary>
    internal List<(int StreamId, T Value)> SnapshotEntries()
    {
        lock (gate)
        {
            var result = new List<(int, T)>(count);
            for (var i = 0; i < ids.Length; i++)
            {
                if (ids[i] != 0)
                    result.Add((ids[i], values[i]!));
            }

            return result;
        }
    }

    /// <summary>Removes and returns every live value, leaving the table empty.</summary>
    internal List<T> DrainAll()
    {
        lock (gate)
        {
            var result = new List<T>(count);
            for (var i = 0; i < ids.Length; i++)
            {
                if (ids[i] != 0)
                {
                    result.Add(values[i]!);
                    ids[i] = 0;
                    values[i] = null;
                }
            }

            count = 0;
            if (ids.Length > InitialCapacity)
                Resize(InitialCapacity);
            return result;
        }
    }

    private void DeleteAt(int hole, int mask)
    {
        var next = (hole + 1) & mask;
        while (ids[next] != 0)
        {
            var ideal = Hash(ids[next]) & mask;
            if (((hole - ideal) & mask) < ((next - ideal) & mask))
            {
                ids[hole] = ids[next];
                values[hole] = values[next];
                hole = next;
            }

            next = (next + 1) & mask;
        }

        ids[hole] = 0;
        values[hole] = null;
    }

    private void Resize(int newCapacity)
    {
        var newIds = new int[newCapacity];
        var newValues = new T?[newCapacity];
        var mask = newCapacity - 1;
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            if (id == 0)
                continue;
            var idx = Hash(id) & mask;
            while (newIds[idx] != 0)
                idx = (idx + 1) & mask;
            newIds[idx] = id;
            newValues[idx] = values[i];
        }

        ids = newIds;
        values = newValues;
    }
}
