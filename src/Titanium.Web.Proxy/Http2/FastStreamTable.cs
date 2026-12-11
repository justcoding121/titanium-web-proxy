using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Stream-id map backed by a slot array. Lookups take a short lock and removal clears the
///     slot so a finished stream does not keep a dictionary node alive.
/// </summary>
internal sealed class FastStreamTable<T> : IEnumerable<KeyValuePair<int, T>>
{
    private readonly Lock _gate = new();
    private Slot[] _slots;
    private int _count;

    internal FastStreamTable(int capacity = 32)
    {
        if (capacity < 1)
            capacity = 1;
        _slots = new Slot[capacity];
    }

    public int Count => Volatile.Read(ref _count);

    public T this[int key]
    {
        get
        {
            if (!TryGetValue(key, out var value))
                throw new KeyNotFoundException();
            return value;
        }
        set
        {
            lock (_gate)
            {
                var slots = _slots;
                var empty = -1;
                for (var i = 0; i < slots.Length; i++)
                {
                    if (!slots[i].Occupied)
                    {
                        if (empty < 0)
                            empty = i;
                        continue;
                    }

                    if (slots[i].Id != key)
                        continue;
                    slots[i].Value = value;
                    return;
                }

                if (empty >= 0)
                {
                    slots[empty] = new Slot(key, value);
                    Volatile.Write(ref _count, _count + 1);
                    return;
                }

                GrowAndAdd(key, value);
            }
        }
    }

    public bool TryAdd(int key, T value)
    {
        lock (_gate)
        {
            var slots = _slots;
            var empty = -1;
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Occupied)
                {
                    if (empty < 0)
                        empty = i;
                    continue;
                }

                if (slots[i].Id == key)
                    return false;
            }

            if (empty >= 0)
            {
                slots[empty] = new Slot(key, value);
                Volatile.Write(ref _count, _count + 1);
                return true;
            }

            GrowAndAdd(key, value);
            return true;
        }
    }

    public bool TryGetValue(int key, out T value)
    {
        lock (_gate)
        {
            var slots = _slots;
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Occupied || slots[i].Id != key)
                    continue;
                value = slots[i].Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public bool ContainsKey(int key) => TryGetValue(key, out _);

    public bool TryRemove(int key, out T value)
    {
        lock (_gate)
        {
            var slots = _slots;
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Occupied || slots[i].Id != key)
                    continue;
                value = slots[i].Value;
                slots[i] = default;
                Volatile.Write(ref _count, _count - 1);
                return true;
            }
        }

        value = default!;
        return false;
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_slots);
            Volatile.Write(ref _count, 0);
        }
    }

    public T[] Values
    {
        get
        {
            lock (_gate)
            {
                if (_count == 0)
                    return Array.Empty<T>();
                var values = new T[_count];
                var write = 0;
                var slots = _slots;
                for (var i = 0; i < slots.Length; i++)
                {
                    if (!slots[i].Occupied)
                        continue;
                    values[write++] = slots[i].Value;
                }

                return values;
            }
        }
    }

    public IEnumerator<KeyValuePair<int, T>> GetEnumerator()
    {
        KeyValuePair<int, T>[] snapshot;
        lock (_gate)
        {
            snapshot = new KeyValuePair<int, T>[_count];
            var write = 0;
            var slots = _slots;
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Occupied)
                    continue;
                snapshot[write++] = new KeyValuePair<int, T>(slots[i].Id, slots[i].Value);
            }
        }

        return ((IEnumerable<KeyValuePair<int, T>>)snapshot).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void GrowAndAdd(int key, T value)
    {
        var grown = new Slot[_slots.Length * 2];
        var write = 0;
        var slots = _slots;
        for (var i = 0; i < slots.Length; i++)
        {
            if (!slots[i].Occupied)
                continue;
            grown[write++] = slots[i];
        }

        grown[write] = new Slot(key, value);
        _slots = grown;
        Volatile.Write(ref _count, write + 1);
    }

    private struct Slot
    {
        public int Id;
        public T Value;
        public bool Occupied;

        public Slot(int id, T value)
        {
            Id = id;
            Value = value;
            Occupied = true;
        }
    }
}
