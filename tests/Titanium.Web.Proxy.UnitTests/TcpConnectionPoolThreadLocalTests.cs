using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class TcpConnectionPoolThreadLocalTests
{
    [TestMethod]
    public async Task SameThreadReleaseThenRent_ReusesTheParkedSocket()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var connection = Open(proxy, peers, "tl-hit");
        try
        {
            await factory.Release(connection);
            Assert.AreEqual(1, factory.ThreadLocalParkedCountForTests);
            Assert.IsTrue(factory.TryRentPooled(proxy, "tl-hit", null, out var rented));
            Assert.AreSame(connection, rented);
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);

            await factory.Release(connection);
            Assert.IsTrue(factory.TryRentPooled(proxy, "tl-hit", null, out rented));
            Assert.AreSame(connection, rented);
        }
        finally
        {
            Cleanup(factory, connection, peers);
        }
    }

    [TestMethod]
    public async Task OverflowAndOtherThread_FallBackToTheSharedPool()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.MaxCachedConnections = 8;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var parked = new List<LeaseProbe>();
        LeaseProbe? overflow = null;
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var connection = Open(proxy, peers, "tl-overflow-" + i);
                parked.Add(connection);
                await factory.Release(connection);
            }

            Assert.AreEqual(4, factory.ThreadLocalParkedCountForTests);

            overflow = Open(proxy, peers, "tl-overflow-shared");
            await factory.Release(overflow);
            Assert.AreEqual(4, factory.ThreadLocalParkedCountForTests);

            TcpServerConnection? fromOtherThread = null;
            var other = new Thread(() =>
            {
                factory.TryRentPooled(proxy, "tl-overflow-shared", null, out fromOtherThread);
            });
            other.Start();
            other.Join();
            Assert.AreSame(overflow, fromOtherThread);
            await factory.Release(overflow);
            overflow = null;

            Assert.IsTrue(factory.TryRentPooled(proxy, "tl-overflow-0", null, out var sameThread));
            Assert.AreSame(parked[0], sameThread);
            await factory.Release(sameThread!);
        }
        finally
        {
            factory.ClearPools();
            factory.EvictStalePooledConnections();
            foreach (var connection in parked)
            {
                if (connection.DisposeCount == 0)
                {
                    connection.Dispose();
                }
            }

            if (overflow != null && overflow.DisposeCount == 0)
            {
                overflow.Dispose();
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task SameKeySecondRelease_GoesToTheSharedPool()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.MaxCachedConnections = 8;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var first = Open(proxy, peers, "tl-same-key");
        var second = Open(proxy, peers, "tl-same-key");
        try
        {
            await factory.Release(first);
            await factory.Release(second);
            Assert.AreEqual(1, factory.ThreadLocalParkedCountForTests);

            TcpServerConnection? stolen = null;
            var other = new Thread(() =>
            {
                factory.TryRentPooled(proxy, "tl-same-key", null, out stolen);
            });
            other.Start();
            other.Join();
            Assert.AreSame(second, stolen);

            Assert.IsTrue(factory.TryRentPooled(proxy, "tl-same-key", null, out var local));
            Assert.AreSame(first, local);
            await factory.Release(first);
            if (stolen != null)
            {
                await factory.Release(stolen);
            }
        }
        finally
        {
            Cleanup(factory, first, peers);
            if (second.DisposeCount == 0)
            {
                second.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task StaleAndClosedParkedSockets_AreEvicted()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.ConnectionTimeOutSeconds = 30;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var stale = Open(proxy, peers, "tl-stale");
        var closed = Open(proxy, peers, "tl-closed");
        try
        {
            await factory.Release(stale);
            stale.LastAccessTick64 = 1;
            Assert.IsFalse(factory.TryRentPooled(proxy, "tl-stale", null, out _));
            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, stale.DisposeCount);

            await factory.Release(closed);
            closed.Stream.Dispose();
            Assert.IsTrue(closed.IsClosed);
            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, closed.DisposeCount);
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);
        }
        finally
        {
            Cleanup(factory, stale, peers);
            if (closed.DisposeCount == 0)
            {
                closed.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task DeadOwnerThread_SweepDisposesParkedSockets()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.ConnectionTimeOutSeconds = 60;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var connection = Open(proxy, peers, "tl-dead-thread");
        try
        {
            Exception? error = null;
            var owner = new Thread(() =>
            {
                try
                {
                    factory.Release(connection).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            owner.Start();
            owner.Join();
            Assert.IsNull(error);
            Assert.AreEqual(1, factory.ThreadLocalParkedCountForTests);

            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, connection.DisposeCount);
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);
        }
        finally
        {
            Cleanup(factory, connection, peers);
        }
    }

    [TestMethod]
    public async Task ClearPoolsAndDispose_DrainParkedThreadLocalSockets()
    {
        var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var parked = Open(proxy, peers, "tl-clear");
        try
        {
            await factory.Release(parked);
            Assert.AreEqual(1, factory.ThreadLocalParkedCountForTests);
            factory.ClearPools();
            Assert.AreEqual(1, parked.DisposeCount);
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);

            var disposed = Open(proxy, peers, "tl-dispose");
            await factory.Release(disposed);
            Assert.AreEqual(1, factory.ThreadLocalParkedCountForTests);
            proxy.Dispose();
            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, disposed.DisposeCount);
        }
        finally
        {
            if (parked.DisposeCount == 0)
            {
                parked.Dispose();
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }

            proxy.Dispose();
        }
    }

    [TestMethod]
    public async Task IdleCap_CountsParkedThreadLocalSockets()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.MaxCachedConnections = 1;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var first = Open(proxy, peers, "tl-cap");
        var second = Open(proxy, peers, "tl-cap");
        try
        {
            await factory.Release(first);
            await factory.Release(second);
            factory.EvictStalePooledConnections();

            var rented = 0;
            if (factory.TryRentPooled(proxy, "tl-cap", null, out var a) && a != null)
            {
                rented++;
                await factory.Release(a);
            }

            Assert.AreEqual(1, rented);
            Assert.AreEqual(1, first.DisposeCount + second.DisposeCount);
        }
        finally
        {
            factory.ClearPools();
            factory.EvictStalePooledConnections();
            if (first.DisposeCount == 0)
            {
                first.Dispose();
            }

            if (second.DisposeCount == 0)
            {
                second.Dispose();
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task MissMismatchDisabledAndRemovedBucket_KeepPoolInvariants()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var parked = Open(proxy, peers, "tl-miss-a");
        var other = Open(proxy, peers, "tl-miss-b");
        try
        {
            Assert.IsFalse(factory.TryRentPooled(proxy, "tl-miss-a", null, out _));
            await factory.Release(parked);
            await factory.Release(other);
            Assert.IsFalse(factory.TryRentPooled(proxy, "tl-miss-missing", null, out _));
            Assert.IsTrue(factory.TryRentPooled(proxy, "tl-miss-a", null, out var hit));
            Assert.AreSame(parked, hit);

            await factory.Release(parked);
            var foreign = (TcpConnectionFactory.ConnectionBucket)Activator.CreateInstance(
                typeof(TcpConnectionFactory.ConnectionBucket), true)!;
            Assert.IsFalse(factory.TryRentFromBucket(proxy, foreign, null, out _));
            Assert.IsTrue(factory.TryRentFromBucket(proxy, parked.PoolBucket!, null, out hit));
            Assert.AreSame(parked, hit);

            await factory.Release(parked);
            parked.PoolBucket!.MarkRemoved();
            Assert.IsFalse(factory.TryRentPooled(proxy, "tl-miss-a", null, out _));
            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, parked.DisposeCount);

            proxy.EnableConnectionPool = false;
            var disabled = Open(proxy, peers, "tl-disabled");
            await factory.Release(disabled);
            Assert.AreEqual(1, factory.ThreadLocalParkedCountForTests);
            Assert.IsFalse(factory.TryRentPooled(proxy, "tl-disabled", null, out _));
            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, disabled.DisposeCount);
            Assert.AreEqual(1, other.DisposeCount);
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);
        }
        finally
        {
            proxy.EnableConnectionPool = true;
            factory.ClearPools();
            factory.EvictStalePooledConnections();
            if (parked.DisposeCount == 0)
            {
                parked.Dispose();
            }

            if (other.DisposeCount == 0)
            {
                other.Dispose();
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task TryEvictOneIdle_TakesAParkedThreadLocalSocket()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        var factory = proxy.TcpConnectionFactory;
        var peers = new List<Socket>();
        var connection = Open(proxy, peers, "tl-evict");
        try
        {
            await factory.Release(connection);
            var evict = typeof(TcpConnectionFactory).GetMethod("TryEvictOneIdle",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNotNull(evict);
            Assert.IsTrue((bool)evict.Invoke(factory, new object[] { "tl-evict" })!);
            factory.EvictStalePooledConnections();
            Assert.AreEqual(1, connection.DisposeCount);
            Assert.IsFalse(factory.TryRentPooled(proxy, "tl-evict", null, out _));
        }
        finally
        {
            Cleanup(factory, connection, peers);
        }
    }

    [TestMethod]
    public void DisposedFactory_DoesNotLeakViaThreadLocalAndRejectsLateOps()
    {
        var peers = new List<Socket>();
        LeaseProbe? late = null;
        try
        {
            var proxy = new ProxyServer(userTrustRootCertificate: false);
            proxy.EnableConnectionPool = true;
            var factory = proxy.TcpConnectionFactory;
            var parked = Open(proxy, peers, "tl-gc");
            factory.Release(parked).GetAwaiter().GetResult();
            Assert.AreEqual(1, factory.ThreadLocalParkedCountForTests);

            var field = typeof(TcpConnectionFactory).GetField("_threadLocalOriginCache",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            var threadLocal = (ThreadLocal<TcpConnectionFactory.ThreadOriginCache>?)field.GetValue(factory);
            Assert.IsNotNull(threadLocal);
            Assert.IsTrue(threadLocal.IsValueCreated);

            late = Open(proxy, peers, "tl-late");
            proxy.Dispose();

            Assert.AreEqual(1, parked.DisposeCount);
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);
            Assert.IsNull(field.GetValue(factory));
            var disposedObserved = false;
            try
            {
                _ = threadLocal.IsValueCreated;
            }
            catch (ObjectDisposedException)
            {
                disposedObserved = true;
            }

            Assert.IsTrue(disposedObserved, "Dispose must dispose _threadLocalOriginCache so TLS slots are released.");
            Assert.IsFalse(factory.TryRentPooled(proxy, "tl-late", null, out _));
            factory.Release(late).GetAwaiter().GetResult();
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);
            Assert.AreEqual(1, late.DisposeCount);
        }
        finally
        {
            if (late != null && late.DisposeCount == 0)
            {
                late.Dispose();
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    [TestMethod]
    public void ConcurrentReleaseRentSweepClearAndEvict_MaintainsZeroParkedAndNoDoubleDispose()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.EnableConnectionPool = true;
        proxy.MaxCachedConnections = 4;
        var factory = proxy.TcpConnectionFactory;
        var evict = typeof(TcpConnectionFactory).GetMethod("TryEvictOneIdle",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(evict);

        var keys = new[] { "tl-stress-0", "tl-stress-1", "tl-stress-2" };
        var allProbes = new System.Collections.Concurrent.ConcurrentBag<LeaseProbe>();
        var allPeers = new System.Collections.Concurrent.ConcurrentBag<Socket>();
        var seenBuckets = new System.Collections.Concurrent.ConcurrentDictionary<TcpConnectionFactory.ConnectionBucket, byte>();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var done = 0;

        LeaseProbe OpenTracked(string key)
        {
            var (local, peer) = Pair();
            allPeers.Add(peer);
            var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool,
                CancellationToken.None);
            var probe = new LeaseProbe(proxy, local, stream, key);
            allProbes.Add(probe);
            return probe;
        }

        try
        {
            var workers = new Thread[4];
            for (var w = 0; w < workers.Length; w++)
            {
                var workerId = w;
                workers[w] = new Thread(() =>
                {
                    try
                    {
                        for (var i = 0; i < 60; i++)
                        {
                            var key = keys[(workerId + i) % keys.Length];
                            if (!factory.TryRentPooled(proxy, key, null, out var rented) || rented == null)
                            {
                                rented = OpenTracked(key);
                            }

                            if (rented.PoolBucket != null)
                            {
                                seenBuckets.TryAdd(rented.PoolBucket, 0);
                            }

                            factory.Release(rented).GetAwaiter().GetResult();
                            if (rented.PoolBucket != null)
                            {
                                seenBuckets.TryAdd(rented.PoolBucket, 0);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }
                });
            }

            var sweeper = new Thread(() =>
            {
                try
                {
                    var tick = 0;
                    while (Volatile.Read(ref done) == 0)
                    {
                        factory.EvictStalePooledConnections();
                        evict.Invoke(factory, new object[] { keys[tick % keys.Length] });
                        if ((tick & 3) == 0)
                        {
                            factory.ClearPools();
                        }

                        tick++;
                        Thread.Yield();
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });

            sweeper.Start();
            foreach (var worker in workers)
            {
                worker.Start();
            }

            foreach (var worker in workers)
            {
                worker.Join();
            }

            Volatile.Write(ref done, 1);
            sweeper.Join();

            factory.ClearPools();
            factory.EvictStalePooledConnections();

            Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));
            Assert.AreEqual(0, factory.ThreadLocalParkedCountForTests);
            Assert.IsTrue(seenBuckets.Count > 0);
            foreach (var bucket in seenBuckets.Keys)
            {
                Assert.AreEqual(0, bucket.ParkedCountForTests);
            }

            foreach (var probe in allProbes)
            {
                Assert.AreEqual(1, probe.DisposeCount,
                    $"Expected exactly 1 Dispose per socket (no double-dispose and no stranded socket), got {probe.DisposeCount}.");
            }
        }
        finally
        {
            factory.ClearPools();
            factory.EvictStalePooledConnections();
            foreach (var probe in allProbes)
            {
                if (probe.DisposeCount == 0)
                {
                    probe.Dispose();
                }
            }

            foreach (var peer in allPeers)
            {
                peer.Dispose();
            }
        }
    }

    [TestMethod]
    public void ThreadOriginCache_AndBucketReservation_EnforceCapacityAndSlotInvariants()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var peers = new List<Socket>();
        var probes = new List<LeaseProbe>();
        try
        {
            var bucket = new TcpConnectionFactory.ConnectionBucket();
            Assert.IsFalse(bucket.TryReserveParked(0));
            Assert.IsTrue(bucket.TryReserveParked(1));
            Assert.AreEqual(1, bucket.ParkedCountForTests);
            Assert.IsFalse(bucket.TryReserveParked(1));
            bucket.ReleaseParked();
            Assert.AreEqual(0, bucket.ParkedCountForTests);
            bucket.MarkRemoved();
            Assert.IsFalse(bucket.TryReserveParked(4));

            var liveBucket = new TcpConnectionFactory.ConnectionBucket();
            var cache = new TcpConnectionFactory.ThreadOriginCache(Thread.CurrentThread);
            for (var i = 0; i < 4; i++)
            {
                var probe = Open(proxy, peers, "tl-slot-" + i);
                probes.Add(probe);
                Assert.IsTrue(cache.TryPark(probe, liveBucket, out var slot));
                Assert.AreEqual(i, slot);
            }

            var dup = Open(proxy, peers, "tl-slot-0");
            probes.Add(dup);
            Assert.IsFalse(cache.TryPark(dup, liveBucket, out _));

            var extra = Open(proxy, peers, "tl-slot-extra");
            probes.Add(extra);
            Assert.IsFalse(cache.TryPark(extra, liveBucket, out _));

            Assert.IsFalse(cache.TryTake(0, extra));
            Assert.IsTrue(cache.TryTake(0, probes[0]));
            Assert.AreEqual(3, cache.ParkedCount);
            Assert.IsFalse(cache.TryTake(0, probes[0]));

            Assert.IsTrue(cache.TryPark(extra, liveBucket, out var reusedSlot));
            Assert.AreEqual(0, reusedSlot);
            Assert.IsFalse(cache.TryStealKey("tl-slot-missing", out _, out _));
            Assert.IsTrue(cache.TryStealKey("tl-slot-extra", out var stolen, out var stolenBucket));
            Assert.AreSame(extra, stolen);
            Assert.AreSame(liveBucket, stolenBucket);
        }
        finally
        {
            foreach (var probe in probes)
            {
                if (probe.DisposeCount == 0)
                {
                    probe.Dispose();
                }
            }

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    private static LeaseProbe Open(ProxyServer proxy, List<Socket> peers, string cacheKey)
    {
        var (local, peer) = Pair();
        peers.Add(peer);
        var stream = new HttpServerStream(proxy, new NetworkStream(local, ownsSocket: true), proxy.BufferPool,
            CancellationToken.None);
        return new LeaseProbe(proxy, local, stream, cacheKey);
    }

    private static void Cleanup(TcpConnectionFactory factory, LeaseProbe connection, List<Socket> peers)
    {
        factory.ClearPools();
        factory.EvictStalePooledConnections();
        if (connection.DisposeCount == 0)
        {
            connection.Dispose();
        }

        foreach (var peer in peers)
        {
            peer.Dispose();
        }
    }

    private static (Socket Local, Socket Peer) Pair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        local.Connect(listener.LocalEndPoint!);
        var peer = listener.Accept();
        return (local, peer);
    }

    private sealed class LeaseProbe : TcpServerConnection
    {
        private int _disposeCount;

        internal LeaseProbe(ProxyServer proxy, Socket socket, HttpServerStream stream, string cacheKey)
            : base(proxy, socket, stream, "127.0.0.1", 9, false, default, new Version(1, 1), null, null, cacheKey)
        {
        }

        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Increment(ref _disposeCount) > 1)
            {
                return;
            }

            base.Dispose(disposing);
        }
    }
}
