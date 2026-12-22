using System;
using System.Threading;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     A fixed-capacity pool split into <see cref="ShardCount" /> independent shards, hashed by the managed thread that
///     rents and returns.
///     <para>
///         The single lock this replaces was taken four times per request — once to take a request runner, once to give it
///         back, and the same pair for the QUIC stream wrapper — and on a 64-stream connection every one of those
///         acquisitions was contended by definition. A shard is a lock plus a small array, so a thread that keeps
///         returning to the same shard pays an uncontended monitor, and the item it gets back is usually the one it just
///         returned, which is the one whose buffers are still warm.
///     </para>
///     <para>
///         Capacity is still the global <see cref="PoolCapacity" />: a shard holds at most its own share, and a shard that
///         cannot serve a rent asks the shared counter for a new instance under the create lock, which is the only global
///         lock left on the path and is taken once per instance for the life of the process.
///     </para>
/// </summary>
internal sealed class H3ShardedPool<T>
    where T : class
{
    /// <summary>Shards a pool splits into. Sixteen is the mask the thread id is folded with.</summary>
    internal const int ShardCount = 16;

    private const int ShardMask = ShardCount - 1;

    private readonly T?[][] _shards;

    private readonly int[] _pooled;

    private readonly Lock[] _gates;

    private readonly Lock _createGate = new();

    private readonly Func<T> _factory;

    private int _created;

    internal H3ShardedPool(int capacity, Func<T> factory)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentNullException.ThrowIfNull(factory);
        Capacity = capacity;
        _factory = factory;
        _shards = new T?[ShardCount][];
        _pooled = new int[ShardCount];
        _gates = new Lock[ShardCount];
        // One share per shard, with the remainder spread over the first few, so the shares add up to the capacity exactly.
        int share = capacity / ShardCount;
        int extra = capacity % ShardCount;
        for (int i = 0; i < ShardCount; i++)
        {
            _shards[i] = new T?[share + (i < extra ? 1 : 0)];
            _gates[i] = new Lock();
        }
    }

    /// <summary>Instances this pool may create in total.</summary>
    internal int Capacity { get; }

    /// <summary>Instances created so far.</summary>
    internal int Created => Volatile.Read(ref _created);

    /// <summary>Instances currently parked across every shard.</summary>
    internal int Pooled
    {
        get
        {
            int total = 0;
            for (int i = 0; i < ShardCount; i++)
            {
                total += Volatile.Read(ref _pooled[i]);
            }

            return total;
        }
    }

    /// <summary>Items parked on the shard the calling thread hashes to. Test hook.</summary>
    internal int PooledOnCallingShard => Volatile.Read(ref _pooled[Shard()]);

    /// <summary>The shard the calling thread hashes to. Test hook.</summary>
    internal static int Shard() => H3ThreadId.Current & ShardMask;

    /// <summary>
    ///     Takes an instance from the calling thread's shard, or creates one while the pool is under capacity. Returns
    ///     false only when every shard is empty and the pool is full.
    /// </summary>
    internal bool TryTake(out T item)
    {
        int shard = Shard();
        if (TryPop(shard, out item))
        {
            return true;
        }

        // A rent that resumes on a different thread than the one that returned the instance hashes elsewhere, and the
        // own shard is then empty while another holds items. One sweep of the rest keeps a busy pool from refusing a rent
        // it could serve; it only runs when the own shard had nothing.
        for (int offset = 1; offset < ShardCount; offset++)
        {
            if (TryPop((shard + offset) & ShardMask, out item))
            {
                return true;
            }
        }

        lock (_createGate)
        {
            if (_created >= Capacity)
            {
                item = null!;
                return false;
            }

            _created++;
        }

        item = _factory();
        return true;
    }

    private bool TryPop(int shard, out T item)
    {
        Lock gate = _gates[shard];
        T?[] slots = _shards[shard];
        lock (gate)
        {
            int count = _pooled[shard];
            if (count == 0)
            {
                item = null!;
                return false;
            }

            count--;
            item = slots[count]!;
            slots[count] = null;
            Volatile.Write(ref _pooled[shard], count);
            return true;
        }
    }

    /// <summary>
    ///     Returns an instance to the calling thread's shard. When that shard is full the instance goes to another shard
    ///     with room; when every shard is full it is dropped and the collector takes it.
    /// </summary>
    internal void Return(T item)
    {
        int shard = Shard();
        if (TryPush(shard, item))
        {
            return;
        }

        // The thread that finishes a request is not always the thread that started it (a read continuation runs on the
        // pool), so a shard can be full while another is empty. One sweep of the others costs nothing on the hot path
        // because it only runs when the own shard refused.
        for (int offset = 1; offset < ShardCount; offset++)
        {
            if (TryPush((shard + offset) & ShardMask, item))
            {
                return;
            }
        }
    }

    private bool TryPush(int shard, T item)
    {
        Lock gate = _gates[shard];
        T?[] slots = _shards[shard];
        lock (gate)
        {
            int count = _pooled[shard];
            if (count >= slots.Length)
            {
                return false;
            }

            slots[count] = item;
            Volatile.Write(ref _pooled[shard], count + 1);
            return true;
        }
    }

    /// <summary>Drops every parked instance. Test hook, so a suite can observe a cold pool.</summary>
    internal void Clear()
    {
        for (int i = 0; i < ShardCount; i++)
        {
            Lock gate = _gates[i];
            lock (gate)
            {
                Array.Clear(_shards[i]);
                Volatile.Write(ref _pooled[i], 0);
            }
        }
    }
}

/// <summary>
///     Caches the calling thread's managed id in a thread-static slot. The id is constant for the thread's lifetime,
///     and reading it through <see cref="Environment.CurrentManagedThreadId" /> is a QCall that the shard hash paid on
///     every rent and return.
/// </summary>
internal static class H3ThreadId
{
    [ThreadStatic]
    private static int t_managedThreadId;

    internal static int Current
    {
        get
        {
            int id = t_managedThreadId;
            if (id == 0)
            {
                id = Environment.CurrentManagedThreadId;
                t_managedThreadId = id;
            }

            return id;
        }
    }
}
