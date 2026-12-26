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
    ///     <see cref="ConnectionBucket" /> stack, so a one-thread HTTP/3 loop keeps the origin
    ///     TCP socket on the same core. Miss, overflow, and a different thread fall back to
    ///     the shared pool. Each live slot counts toward <see cref="ProxyServer.MaxCachedConnections" />.
    /// </summary>
    private const int ThreadOriginSlotCount = 4;

    [ThreadStatic]
    private static ThreadOriginCache? t_originCaches;

    private readonly ConcurrentDictionary<ThreadOriginCache, byte> _threadOriginCaches = new();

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
        for (var i = 0; i < ThreadOriginSlotCount; i++)
        {
            if (!threadCache.TryPeek(i, out var parked, out var parkedKey, out var parkedBucket) || parked == null)
            {
                continue;
            }

            if (bucket != null)
            {
                if (!ReferenceEquals(parkedBucket, bucket) &&
                    !string.Equals(parked.CacheKey, cacheKey, StringComparison.Ordinal))
                {
                    continue;
                }
            }
            else if (!string.Equals(parkedKey, cacheKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (!threadCache.TryTake(i, parked))
            {
                continue;
            }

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

    private bool TryParkThreadLocal(TcpServerConnection connection)
    {
        if (_shuttingDown || disposed || !Server.EnableConnectionPool)
        {
            return false;
        }

        var threadCache = GetThreadCache(create: true);
        if (threadCache == null || threadCache.HasKey(connection.CacheKey) ||
            !threadCache.TryFindEmptySlot(out var slot))
        {
            return false;
        }

        var bucket = ResolveParkBucket(connection);
        if (bucket == null)
        {
            return false;
        }

        var limit = connection.PoolSizeLimit ?? Server.MaxCachedConnections;
        if (!bucket.TryReserveParked(limit))
        {
            return false;
        }

        if (!threadCache.TryPark(slot, connection, bucket))
        {
            bucket.ReleaseParked();
            return false;
        }

        RememberBucket(connection, bucket);
        if (!bucket.IsRemoved && !_shuttingDown)
        {
            return true;
        }

        if (threadCache.TryTake(slot, connection))
        {
            bucket.ReleaseParked();
        }

        return false;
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
        foreach (var threadCache in _threadOriginCaches.Keys)
        {
            var ownerDead = !threadCache.Owner.IsAlive;
            for (var i = 0; i < ThreadOriginSlotCount; i++)
            {
                if (!threadCache.TryPeek(i, out var parked, out _, out var bucket) || parked == null)
                {
                    continue;
                }

                var stale = drainAll
                    || ownerDead
                    || !Server.EnableConnectionPool
                    || parked.LastAccessTick64 < staleBefore
                    || parked.IsClosed
                    || parked.IsDisposalScheduled
                    || (bucket != null && bucket.IsRemoved)
                    || _shuttingDown;
                if (!stale)
                {
                    continue;
                }

                if (!threadCache.TryTake(i, parked))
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

    private ThreadOriginCache? GetThreadCache(bool create)
    {
        for (var current = t_originCaches; current != null; current = current.NextOnThread)
        {
            if (current.Factory == this)
            {
                return current;
            }
        }

        if (!create || disposed)
        {
            return null;
        }

        var created = new ThreadOriginCache(this, Thread.CurrentThread)
        {
            NextOnThread = t_originCaches,
        };
        t_originCaches = created;
        _threadOriginCaches.TryAdd(created, 0);
        return created;
    }

    /// <summary>
    ///     Fixed-size per-thread slot table. Slot connection fields are mutated with
    ///     <see cref="Interlocked" /> so the idle sweep can steal a parked socket.
    /// </summary>
    internal sealed class ThreadOriginCache
    {
        private readonly string?[] _keys = new string?[ThreadOriginSlotCount];

        private readonly TcpServerConnection?[] _connections = new TcpServerConnection?[ThreadOriginSlotCount];

        private readonly ConnectionBucket?[] _buckets = new ConnectionBucket?[ThreadOriginSlotCount];

        internal ThreadOriginCache(TcpConnectionFactory factory, Thread owner)
        {
            Factory = factory;
            Owner = owner;
        }

        internal TcpConnectionFactory Factory { get; }

        internal Thread Owner { get; }

        internal ThreadOriginCache? NextOnThread { get; set; }

        internal int ParkedCount
        {
            get
            {
                var count = 0;
                for (var i = 0; i < ThreadOriginSlotCount; i++)
                {
                    if (Volatile.Read(ref _connections[i]) != null)
                    {
                        count++;
                    }
                }

                return count;
            }
        }

        internal bool HasKey(string cacheKey)
        {
            for (var i = 0; i < ThreadOriginSlotCount; i++)
            {
                if (Volatile.Read(ref _connections[i]) != null &&
                    string.Equals(_keys[i], cacheKey, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal bool TryFindEmptySlot(out int slot)
        {
            for (var i = 0; i < ThreadOriginSlotCount; i++)
            {
                if (Volatile.Read(ref _connections[i]) == null)
                {
                    slot = i;
                    return true;
                }
            }

            slot = -1;
            return false;
        }

        internal bool TryPeek(int slot, out TcpServerConnection? connection, out string? key,
            out ConnectionBucket? bucket)
        {
            connection = Volatile.Read(ref _connections[slot]);
            key = _keys[slot];
            bucket = _buckets[slot];
            return connection != null;
        }

        internal bool TryPark(int slot, TcpServerConnection connection, ConnectionBucket bucket)
        {
            if (Interlocked.CompareExchange(ref _connections[slot], connection, null) != null)
            {
                return false;
            }

            _keys[slot] = connection.CacheKey;
            _buckets[slot] = bucket;
            return true;
        }

        internal bool TryTake(int slot, TcpServerConnection expected)
        {
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _connections[slot], null, expected), expected))
            {
                return false;
            }

            _keys[slot] = null;
            _buckets[slot] = null;
            return true;
        }

        internal bool TryStealKey(string cacheKey, out TcpServerConnection? connection, out ConnectionBucket? bucket)
        {
            connection = null;
            bucket = null;
            for (var i = 0; i < ThreadOriginSlotCount; i++)
            {
                var parked = Volatile.Read(ref _connections[i]);
                if (parked == null || !string.Equals(_keys[i], cacheKey, StringComparison.Ordinal))
                {
                    continue;
                }

                var parkedBucket = _buckets[i];
                if (!TryTake(i, parked))
                {
                    continue;
                }

                connection = parked;
                bucket = parkedBucket;
                return true;
            }

            return false;
        }
    }
}
