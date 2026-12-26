using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Security;
using System.Threading;
using Titanium.Web.Proxy.Diagnostics;

namespace Titanium.Web.Proxy.Network.Tcp;

internal partial class TcpConnectionFactory
{
    /// <summary>
    ///     Per-thread L1 of idle HTTP/1.1 origin sockets. A hit never touches the shared
    ///     <see cref="ConnectionBucket" /> lock or stack, so a one-thread HTTP/3 loop keeps
    ///     the origin TCP socket on the same core. Miss, overflow, and a different thread
    ///     fall back to the shared pool. Each live slot counts toward
    ///     <see cref="ProxyServer.MaxCachedConnections" />.
    /// </summary>
    private const int ThreadOriginSlotCount = 4;

    private ThreadLocal<ThreadOriginCache>? _threadLocalOriginCache = new(trackAllValues: true);

    private readonly ConcurrentDictionary<ThreadOriginCache, byte> _threadOriginCaches = new();

    private enum ThreadParkResult
    {
        Skipped,
        Parked,
        Taken,
    }

    /// <summary>Parked thread-local sockets currently held by this factory. Tests only.</summary>
    internal int ThreadLocalParkedCountForTests
    {
        get
        {
            var total = 0;
            foreach (var cache in _threadOriginCaches.Keys)
            {
                total += cache.ParkedCount;
            }

            return total;
        }
    }

    private bool TryRentThreadLocal(ProxyServer proxyServer, string cacheKey,
        List<SslApplicationProtocol>? applicationProtocols, ConnectionBucket? bucket,
        out TcpServerConnection? connection)
    {
        connection = null;
        var threadCache = GetThreadCache(create: false);
        if (threadCache == null)
        {
            return false;
        }

        long now = Environment.TickCount64;
        while (threadCache.TryTakeMatch(cacheKey, bucket, out var parked, out var parkedBucket) && parked != null)
        {
            parkedBucket?.ReleaseParked();
            if (parkedBucket != null && parkedBucket.IsRemoved)
            {
                if (parked.TryEnterLease())
                {
                    ScheduleDisposal(parked);
                }

                continue;
            }

            if (!AcceptPooled(proxyServer, parked, applicationProtocols, now))
            {
                continue;
            }

            if (parkedBucket != null)
            {
                RememberBucket(parked, parkedBucket);
            }

            ProxyMetrics.PoolReused();
            connection = parked;
            return true;
        }

        return false;
    }

    private ThreadParkResult TryParkThreadLocal(TcpServerConnection connection)
    {
        if (_shuttingDown || disposed || !Server.EnableConnectionPool)
        {
            return ThreadParkResult.Skipped;
        }

        var threadCache = GetThreadCache(create: true);
        if (threadCache == null || !threadCache.CanPark(connection.CacheKey))
        {
            return ThreadParkResult.Skipped;
        }

        var bucket = ResolveParkBucket(connection);
        if (bucket == null)
        {
            return ThreadParkResult.Skipped;
        }

        var limit = connection.PoolSizeLimit ?? Server.MaxCachedConnections;
        if (!bucket.TryReserveParked(limit))
        {
            return ThreadParkResult.Skipped;
        }

        if (!threadCache.TryPark(connection, bucket, out var slot))
        {
            bucket.ReleaseParked();
            return ThreadParkResult.Skipped;
        }

        RememberBucket(connection, bucket);
        if (!bucket.IsRemoved && !_shuttingDown)
        {
            return ThreadParkResult.Parked;
        }

        if (threadCache.TryTake(slot, connection))
        {
            bucket.ReleaseParked();
            return ThreadParkResult.Skipped;
        }

        // Another thread (sweep, ClearPools, or eviction) already took ownership of this socket.
        return ThreadParkResult.Taken;
    }

    private ConnectionBucket? ResolveParkBucket(TcpServerConnection connection)
    {
        var cached = connection.PoolBucket;
        if (cached != null && !cached.IsRemoved)
        {
            return cached;
        }

        poolLock.EnterReadLock();
        try
        {
            if (_shuttingDown)
            {
                return null;
            }

            var bucket = cache.GetOrAdd(connection.CacheKey, static _ => new ConnectionBucket());
            return bucket.IsRemoved ? null : bucket;
        }
        finally
        {
            poolLock.ExitReadLock();
        }
    }

    private bool TryEvictOneThreadLocal(string cacheKey)
    {
        foreach (var threadCache in _threadOriginCaches.Keys)
        {
            if (!threadCache.TryStealKey(cacheKey, out var idle, out var bucket) || idle == null)
            {
                continue;
            }

            bucket?.ReleaseParked();
            if (idle.TryEnterLease())
            {
                ScheduleDisposal(idle);
            }

            return true;
        }

        return false;
    }

    private void SweepThreadLocalConnections(long staleBefore, bool drainAll)
    {
        var poolEnabled = Server.EnableConnectionPool;
        foreach (var threadCache in _threadOriginCaches.Keys)
        {
            var ownerDead = !threadCache.Owner.IsAlive;
            for (var i = 0; i < ThreadOriginSlotCount; i++)
            {
                if (!threadCache.TryTakeStale(i, staleBefore, drainAll, ownerDead, poolEnabled, _shuttingDown,
                        out var parked, out var bucket) || parked == null)
                {
                    continue;
                }

                bucket?.ReleaseParked();
                if (parked.TryEnterLease())
                {
                    ScheduleDisposal(parked);
                }
            }

            // Keep live owner caches registered so a later park after ClearPools is still swept.
            if (ownerDead || disposed)
            {
                _threadOriginCaches.TryRemove(threadCache, out _);
            }
        }
    }

    private void DisposeThreadLocalOriginCache()
    {
        _threadOriginCaches.Clear();
        Interlocked.Exchange(ref _threadLocalOriginCache, null)?.Dispose();
    }

    private ThreadOriginCache? GetThreadCache(bool create)
    {
        if (_shuttingDown || disposed)
        {
            return null;
        }

        var threadLocal = Volatile.Read(ref _threadLocalOriginCache);
        if (threadLocal == null)
        {
            return null;
        }

        try
        {
            if (threadLocal.IsValueCreated)
            {
                return threadLocal.Value;
            }

            if (!create)
            {
                return null;
            }

            var created = new ThreadOriginCache(Thread.CurrentThread);
            threadLocal.Value = created;
            _threadOriginCaches.TryAdd(created, 0);
            if (_shuttingDown || disposed)
            {
                _threadOriginCaches.TryRemove(created, out _);
                return null;
            }

            return created;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Fixed-size per-thread slot table. Slot connection, key, and bucket metadata are
    ///     guarded together by <see cref="_gate" /> so the owning thread and the idle sweep
    ///     never observe torn or clobbered slot state.
    /// </summary>
    internal sealed class ThreadOriginCache
    {
        private readonly Lock _gate = new();

        private readonly string?[] _keys = new string?[ThreadOriginSlotCount];

        private readonly TcpServerConnection?[] _connections = new TcpServerConnection?[ThreadOriginSlotCount];

        private readonly ConnectionBucket?[] _buckets = new ConnectionBucket?[ThreadOriginSlotCount];

        internal ThreadOriginCache(Thread owner)
        {
            Owner = owner;
        }

        internal Thread Owner { get; }

        internal int ParkedCount
        {
            get
            {
                lock (_gate)
                {
                    var count = 0;
                    for (var i = 0; i < ThreadOriginSlotCount; i++)
                    {
                        if (_connections[i] != null)
                        {
                            count++;
                        }
                    }

                    return count;
                }
            }
        }

        internal bool CanPark(string cacheKey)
        {
            lock (_gate)
            {
                var hasEmpty = false;
                for (var i = 0; i < ThreadOriginSlotCount; i++)
                {
                    if (_connections[i] == null)
                    {
                        hasEmpty = true;
                        continue;
                    }

                    if (string.Equals(_keys[i], cacheKey, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                return hasEmpty;
            }
        }

        internal bool TryPark(TcpServerConnection connection, ConnectionBucket bucket, out int slot)
        {
            var cacheKey = connection.CacheKey;
            lock (_gate)
            {
                slot = -1;
                for (var i = 0; i < ThreadOriginSlotCount; i++)
                {
                    if (_connections[i] == null)
                    {
                        if (slot < 0)
                        {
                            slot = i;
                        }

                        continue;
                    }

                    if (string.Equals(_keys[i], cacheKey, StringComparison.Ordinal))
                    {
                        slot = -1;
                        return false;
                    }
                }

                if (slot < 0)
                {
                    return false;
                }

                _connections[slot] = connection;
                _keys[slot] = cacheKey;
                _buckets[slot] = bucket;
                return true;
            }
        }

        internal bool TryTake(int slot, TcpServerConnection expected)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_connections[slot], expected))
                {
                    return false;
                }

                _connections[slot] = null;
                _keys[slot] = null;
                _buckets[slot] = null;
                return true;
            }
        }

        internal bool TryTakeMatch(string cacheKey, ConnectionBucket? bucket,
            out TcpServerConnection? connection, out ConnectionBucket? parkedBucket)
        {
            lock (_gate)
            {
                for (var i = 0; i < ThreadOriginSlotCount; i++)
                {
                    var parked = _connections[i];
                    if (parked == null)
                    {
                        continue;
                    }

                    var matched = bucket != null
                        ? ReferenceEquals(_buckets[i], bucket)
                        : string.Equals(_keys[i], cacheKey, StringComparison.Ordinal);
                    if (!matched)
                    {
                        continue;
                    }

                    connection = parked;
                    parkedBucket = _buckets[i];
                    _connections[i] = null;
                    _keys[i] = null;
                    _buckets[i] = null;
                    return true;
                }
            }

            connection = null;
            parkedBucket = null;
            return false;
        }

        internal bool TryTakeStale(int slot, long staleBefore, bool drainAll, bool ownerDead,
            bool poolEnabled, bool shuttingDown, out TcpServerConnection? connection, out ConnectionBucket? bucket)
        {
            lock (_gate)
            {
                var parked = _connections[slot];
                if (parked == null)
                {
                    connection = null;
                    bucket = null;
                    return false;
                }

                var parkedBucket = _buckets[slot];
                var stale = drainAll
                    || ownerDead
                    || !poolEnabled
                    || parked.LastAccessTick64 < staleBefore
                    || parked.IsClosed
                    || parked.IsDisposalScheduled
                    || (parkedBucket != null && parkedBucket.IsRemoved)
                    || shuttingDown;
                if (!stale)
                {
                    connection = null;
                    bucket = null;
                    return false;
                }

                connection = parked;
                bucket = parkedBucket;
                _connections[slot] = null;
                _keys[slot] = null;
                _buckets[slot] = null;
                return true;
            }
        }

        internal bool TryStealKey(string cacheKey, out TcpServerConnection? connection, out ConnectionBucket? bucket)
        {
            lock (_gate)
            {
                for (var i = 0; i < ThreadOriginSlotCount; i++)
                {
                    var parked = _connections[i];
                    if (parked == null || !string.Equals(_keys[i], cacheKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    connection = parked;
                    bucket = _buckets[i];
                    _connections[i] = null;
                    _keys[i] = null;
                    _buckets[i] = null;
                    return true;
                }
            }

            connection = null;
            bucket = null;
            return false;
        }
    }
}
