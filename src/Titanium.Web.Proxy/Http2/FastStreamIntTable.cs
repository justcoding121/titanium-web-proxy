using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Pending per-stream integer credit. A fixed 128-slot array serves the usual case (a handful of
///     streams with unflushed credit). A dictionary is created only when more than 128 streams hold
///     credit at the same time, so advancing stream ids (1, 3, 5, …) never grow a bucket array.
/// </summary>
internal sealed class FastStreamIntTable
{
    internal const int InlineCapacity = 128;

    private Slot[]? _slots;
    private int _inlineCount;
    private Dictionary<int, int>? _overflow;

    public int Count => _inlineCount + (_overflow?.Count ?? 0);

    /// <summary>Length of the inline slot array once it exists. Stays <see cref="InlineCapacity"/>.</summary>
    public int AllocatedSlots => _slots?.Length ?? 0;

    public bool HasOverflow => _overflow != null;

    /// <summary>
    /// Drops unflushed receive credit for a stream that ended on trailer HEADERS.
    /// A missing id is a no-op, so every HEADERS end-of-stream site can call this.
    /// </summary>
    internal static void ReleaseClosed(FastStreamIntTable table, object gate, int streamId)
    {
        if (streamId <= 0)
            return;
        lock (gate)
            table.Remove(streamId);
    }

    public int this[int streamId]
    {
        get
        {
            if (!TryGetValue(streamId, out var credit))
                throw new KeyNotFoundException();
            return credit;
        }
        set => Set(streamId, value);
    }

    public bool TryGetValue(int streamId, out int credit)
    {
        var slots = _slots;
        if (slots != null)
        {
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Occupied || slots[i].Id != streamId)
                    continue;
                credit = slots[i].Credit;
                return true;
            }
        }

        if (_overflow != null && _overflow.TryGetValue(streamId, out credit))
            return true;

        credit = 0;
        return false;
    }

    public bool Remove(int streamId)
    {
        var slots = _slots;
        if (slots != null)
        {
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Occupied || slots[i].Id != streamId)
                    continue;
                slots[i] = default;
                _inlineCount--;
                return true;
            }
        }

        if (_overflow == null || !_overflow.Remove(streamId))
            return false;

        if (_overflow.Count == 0)
            _overflow = null;
        return true;
    }

    public void Clear()
    {
        if (_slots != null)
            Array.Clear(_slots);
        _inlineCount = 0;
        _overflow = null;
    }

    public List<KeyValuePair<int, int>> ToList()
    {
        var list = new List<KeyValuePair<int, int>>(Count);
        var slots = _slots;
        if (slots != null)
        {
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].Occupied)
                    list.Add(new KeyValuePair<int, int>(slots[i].Id, slots[i].Credit));
            }
        }

        if (_overflow != null)
        {
            foreach (var entry in _overflow)
                list.Add(entry);
        }

        return list;
    }

    private void Set(int streamId, int credit)
    {
        var slots = EnsureSlots();
        for (var i = 0; i < slots.Length; i++)
        {
            if (!slots[i].Occupied || slots[i].Id != streamId)
                continue;
            slots[i].Credit = credit;
            return;
        }

        if (_overflow != null && _overflow.ContainsKey(streamId))
        {
            _overflow[streamId] = credit;
            return;
        }

        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i].Occupied)
                continue;
            slots[i] = new Slot(streamId, credit);
            _inlineCount++;
            return;
        }

        _overflow ??= new Dictionary<int, int>();
        _overflow[streamId] = credit;
    }

    private Slot[] EnsureSlots() => _slots ??= new Slot[InlineCapacity];

    private struct Slot
    {
        public int Id;
        public int Credit;
        public bool Occupied;

        public Slot(int id, int credit)
        {
            Id = id;
            Credit = credit;
            Occupied = true;
        }
    }
}
